using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// The scheduled task behind "Start with Windows, in the tray": opens the lab hidden in the tray ("--tray") when this account signs in.
    /// A task and not the Run key: the lab needs administrator rights, and only a task gets them without a question at every start.
    /// It starts the same protected copy as the reapply task (StartupTask: why, and what keeps it equal to the exe in use).
    /// </summary>
    internal static class TrayTask
    {
        internal const string Arg = "--tray";
        internal static string Prefix = "GpuCurveLab Tray ";   // + the account's SID: every account has its own. Changed by tests only, like the next
        internal static string TasksDir = Path.Combine(Environment.SystemDirectory, "Tasks");
        private static string Sid { get { using (WindowsIdentity me = WindowsIdentity.GetCurrent()) return me.User.Value; } }

        /// <summary>The tick box is the task: on = it exists.</summary>
        public static bool On { get { try { return File.Exists(Path.Combine(TasksDir, Prefix + Sid)); } catch { return false; } } }
        /// <summary>Some account's task needs the copy. Can't tell = yes.</summary>
        internal static bool Any() { try { return Directory.GetFiles(TasksDir, Prefix + "*").Length > 0; } catch { return true; } }

        public static string BuildXml(string exe, string sid)
        {
            Func<string, string> x = s => SecurityElement.Escape(s);
            // 40 s: after the reapply task (25 s), so the lab opens on the curve that one put back
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>Opens GPU Curve Lab in the tray when you sign in. Untick \"Start with Windows, in the tray\" in the app's Settings to remove this task.</Description></RegistrationInfo>\r\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + sid + "</UserId><Delay>PT40S</Delay></LogonTrigger></Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + sid + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
                "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                "<AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>5</Priority></Settings>\r\n" +   // no time limit; 5 = normal priority
                "  <Actions Context=\"Author\"><Exec><Command>" + x(exe) + "</Command><Arguments>" + Arg + "</Arguments><WorkingDirectory>" + x(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions>\r\n</Task>\r\n";
        }

        public static bool Install(out string error)
        {
            // Started with another account's password: the task would wait for THAT account to sign in.
            string here = SessionUser();
            if (here != null && !string.Equals(here, Environment.UserName, StringComparison.OrdinalIgnoreCase))
            { error = "the Windows account " + here + " has no administrator rights, so Windows can't open the lab for it by itself."; return false; }
            return StartupTask.Create(Prefix + Sid, BuildXml(StartupTask.TaskExe, Sid), out error);
        }

        public static void Remove()
        {
            string o; StartupTask.Run("/Delete /TN \"" + Prefix + Sid + "\" /F", out o);
            StartupTask.Tidy();
        }

        /// <summary>At the lab's start: the copy follows an update of the exe in use.</summary>
        public static void Refresh() { string e; if (On && !StartupTask.CopyOk()) Install(out e); }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)] private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int what, out IntPtr text, out int bytes);
        [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr p);
        /// <summary>Who is signed in at this screen; null = can't tell.</summary>
        private static string SessionUser()
        {
            IntPtr p; int n;
            try { if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, 5, out p, out n)) return null; } catch { return null; }   // -1 = this session, 5 = WTSUserName
            try { string s = Marshal.PtrToStringUni(p); return string.IsNullOrEmpty(s) ? null : s; } finally { WTSFreeMemory(p); }
        }
    }

    /// <summary>
    /// One lab per sign-in: with a lab in the tray, opening the app again brings that window up. The open lab leaves its version and process id
    /// in shared memory (gone with the process) and listens to two events. A newer exe offers to take the place of an older lab.
    /// </summary>
    internal static class OneLab
    {
        internal static string Name = @"Local\GpuCurveLab.Open";   // changed by tests only
        private static MemoryMappedFile _mine; private static EventWaitHandle _show, _quit;
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);

        /// <summary>Only a normal start counts: previews and debug starts open beside a running lab, as always.</summary>
        internal static bool Plain(string[] args) { return args.Length == 0 || args[0] == TrayTask.Arg || args[0] == "--updated" || args[0] == "--waitpid"; }

        private static bool Claim(Version me)
        {
            try { _mine = MemoryMappedFile.CreateNew(Name, 256); }
            catch (IOException) { return false; }   // there is one
            using (var w = new BinaryWriter(_mine.CreateViewStream())) { w.Write(Process.GetCurrentProcess().Id); w.Write(me.ToString()); }
            _show = new EventWaitHandle(false, EventResetMode.ManualReset, Name + ".Show"); _quit = new EventWaitHandle(false, EventResetMode.ManualReset, Name + ".Quit");
            return true;
        }

        /// <summary>null = no lab is open. A lab that is just starting may not have written its version yet: 0.0.</summary>
        private static Version Running(out int pid)
        {
            pid = 0;
            try
            {
                using (MemoryMappedFile m = MemoryMappedFile.OpenExisting(Name, MemoryMappedFileRights.Read))
                using (var r = new BinaryReader(m.CreateViewStream(0, 0, MemoryMappedFileAccess.Read)))
                    for (int i = 0; ; i++) { r.BaseStream.Position = 0; pid = r.ReadInt32(); Version v; if (Version.TryParse(r.ReadString(), out v)) return v; if (i == 20) return new Version(0, 0); Thread.Sleep(50); }
            }
            catch (FileNotFoundException) { return null; }
            catch { return new Version(0, 0); }
        }

        /// <summary>Sets an event of the running lab and waits until it has reacted to it.</summary>
        private static bool Tell(string what, int seconds)
        {
            try
            {
                using (EventWaitHandle e = EventWaitHandle.OpenExisting(Name + what))
                {
                    e.Set();
                    for (int i = 0; i < seconds * 10; i++) { if (!e.WaitOne(0)) return true; Thread.Sleep(100); }
                }
            }
            catch { }
            return false;
        }

        /// <summary>True: a lab is open already and has been shown; this one ends. ask(running version) = take its place?</summary>
        public static bool Elsewhere(bool tray, Version me, Func<Version, bool> ask, Action<string> say)
        {
            for (int again = 0; !Claim(me); again++)
            {
                int pid; Version other = Running(out pid);
                if (other == null) { if (again < 50) { Thread.Sleep(100); continue; } return false; }   // it has just closed
                if (tray) return true;   // it is where it should be
                AllowSetForegroundWindow(pid);   // Windows lets it come to the front only with this one's permission
                if (other < me && other.Major + other.Minor > 0 && ask(other))
                {
                    if (Tell(".Quit", 10)) for (int i = 0; i < 200; i++) { if (Running(out pid) == null) break; Thread.Sleep(100); }
                    if (Running(out pid) == null) continue;
                    say("The open lab is still busy with a scan or test. Stop it there, close it, and open the new version again.");
                    return true;
                }
                if (Tell(".Show", 15)) return true;
                if (Running(out pid) == null && again < 50) continue;   // it closed just now
                say("GPU Curve Lab is already open but does not answer. End GpuCurveLab.exe in the Task Manager, then open it again.");
                return true;
            }
            return false;
        }

        /// <summary>The open lab: show and quit run on the window's thread.</summary>
        public static void Listen(Control window, Action show, Action quit)
        {
            if (_mine == null) return;
            var on = new Action<EventWaitHandle, Action>((e, act) => new Thread(() =>
            {
                try { while (true) { e.WaitOne(); window.Invoke((MethodInvoker)delegate { e.Reset(); }); window.BeginInvoke(act); } }
                catch (InvalidOperationException) { }   // the window is gone (ObjectDisposedException is one too)
            }) { IsBackground = true, Name = "one lab" }.Start());
            on(_show, show); on(_quit, quit);
        }
    }
}
