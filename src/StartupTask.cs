using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace GpuLab
{
    /// <summary>
    /// The scheduled task behind "Reapply at startup / wake": runs "GpuCurveLab.exe --reapply" when anyone signs in and
    /// when Windows comes back from sleep. It exists only while the tick box is on; nothing is installed otherwise.
    /// It runs as SYSTEM (issue 5): the curve belongs to the GPU, not to a user, and up to 0.3.13 the task ran only for the
    /// account that ticked the box. A standard account could not run it itself: the exe needs administrator rights.
    /// What runs as SYSTEM must not be replaceable by others: a folder made on C:\ or D:\ lets every account change its files,
    /// and Downloads this user's programs that are not elevated. So the task starts a copy of this exe in a folder only
    /// administrators can write to (TaskExe). Install puts it there, IsCurrent keeps it equal to the exe in use, Remove deletes it.
    /// Wake triggers (System log): Power-Troubleshooter 1 = resume from S3 sleep / hibernate, Kernel-Power 507 =
    /// leaving Modern Standby. A PC logs one or the other; the reapply itself does nothing if the curve is still there.
    /// </summary>
    internal static class StartupTask
    {
        internal static string Name = "GpuCurveLab Reapply";   // never changed, except by tests\ReapplyCheck.cs (these three)
        /// <summary>Its own folder, not "GpuCurveLab": someone may keep the lab itself there, and Remove deletes this one.</summary>
        internal static string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GpuCurveLab Reapply");
        /// <summary>Stands in for schtasks.exe in the tests, so they never touch a real task.</summary>
        internal static Func<string, KeyValuePair<int, string>> FakeSchtasks = null;
        private const string SystemSid = "S-1-5-18";

        private static string ExePath { get { return Process.GetCurrentProcess().MainModule.FileName; } }

        /// <summary>The copy the task starts.</summary>
        public static string TaskExe { get { return Path.Combine(Dir, "GpuCurveLab.exe"); } }

        private static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        public static string BuildXml(string exe)
        {
            Func<string, string> x = s => SecurityElement.Escape(s);
            string wake = "<QueryList><Query Id=\"0\" Path=\"System\">" +
                "<Select Path=\"System\">*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]</Select>" +
                "<Select Path=\"System\">*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=507]]</Select>" +
                "</Query></QueryList>";
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n");
            sb.Append("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n");
            sb.Append("  <RegistrationInfo><Description>Puts back the GPU curve last applied in GPU Curve Lab (startup and wake). Untick \"Reapply at startup / wake\" in the app to remove this task.</Description></RegistrationInfo>\r\n");
            sb.Append("  <Triggers>\r\n");
            sb.Append("    <LogonTrigger><Enabled>true</Enabled><Delay>PT25S</Delay></LogonTrigger>\r\n");
            sb.Append("    <EventTrigger><Enabled>true</Enabled><Subscription>" + x(wake) + "</Subscription><Delay>PT20S</Delay></EventTrigger>\r\n");
            sb.Append("  </Triggers>\r\n");
            // M-Helper only accepts the task with this RunLevel (its CurveLabLink.TaskExe).
            sb.Append("  <Principals><Principal id=\"Author\"><UserId>" + SystemSid + "</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n");
            sb.Append("  <Settings>\r\n");
            // Queue, not IgnoreNew: a logoff no longer ends a run, so one can still be in its 60 s guard at the next sign-in
            // (with Windows' fast startup even across a shutdown). The new run then follows it instead of being dropped.
            sb.Append("    <MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>\r\n");
            sb.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n");
            sb.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n");
            sb.Append("    <AllowHardTerminate>true</AllowHardTerminate>\r\n");
            sb.Append("    <StartWhenAvailable>false</StartWhenAvailable>\r\n");
            sb.Append("    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n");
            sb.Append("    <Enabled>true</Enabled>\r\n");
            sb.Append("    <Hidden>false</Hidden>\r\n");
            sb.Append("    <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>\r\n");
            sb.Append("    <Priority>7</Priority>\r\n");
            sb.Append("  </Settings>\r\n");
            sb.Append("  <Actions Context=\"Author\"><Exec><Command>" + x(exe) + "</Command><Arguments>--reapply</Arguments><WorkingDirectory>" + x(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions>\r\n");
            sb.Append("</Task>\r\n");
            return sb.ToString();
        }

        internal static int Run(string args, out string output)
        {
            output = "";
            if (FakeSchtasks != null) { KeyValuePair<int, string> r = FakeSchtasks(args); output = r.Value; return r.Key; }
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (Process p = Process.Start(psi))
                {
                    var err = new StringBuilder();
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) err.AppendLine(e.Data); };
                    p.BeginErrorReadLine();
                    output = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } output = "schtasks timed out"; return -1; }
                    p.WaitForExit();   // lets the async stderr reader finish (audit F-31)
                    if (p.ExitCode != 0 && err.Length > 0) output = err.ToString().Trim();
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { output = ex.Message; return -1; }
        }

        /// <summary>The exe the installed task starts; null = no task.</summary>
        public static string InstalledExe() { bool unsure; return InstalledExe(out unsure); }

        /// <summary>As InstalledExe(); unsure = the query failed (timeout, access denied, Task Scheduler busy) while the
        /// task may well exist: null then means "can't tell", not "no task" (audit F-07).</summary>
        public static string InstalledExe(out bool unsure) { string xml; return InstalledExe(out unsure, out xml); }

        private static string InstalledExe(out bool unsure, out string xml)
        {
            unsure = false;
            int rc = Run("/Query /TN \"" + Name + "\" /XML", out xml);
            if (rc != 0) { unsure = rc == -1 || TaskFileExists(); return null; }
            int a = xml.IndexOf("<Command>", StringComparison.OrdinalIgnoreCase), b = xml.IndexOf("</Command>", StringComparison.OrdinalIgnoreCase);
            if (a < 0 || b < a) return "";
            return xml.Substring(a + 9, b - a - 9).Replace("&amp;", "&").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&lt;", "<").Replace("&gt;", ">").Trim().Trim('"');
        }

        /// <summary>The task's own file (System32\Tasks): readable without schtasks, language-independent. Unreadable
        /// (no admin) counts as "may exist".</summary>
        private static bool TaskFileExists()
        {
            try { using (WindowsIdentity me = WindowsIdentity.GetCurrent()) return File.Exists(Path.Combine(Path.Combine(Environment.SystemDirectory, "Tasks"), Name)) || !new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return true; }
        }

        /// <summary>The task runs for every account; false = made by 0.3.13 or older, for one account only.</summary>
        internal static bool ForEveryone(string xml) { return xml.IndexOf("<UserId>" + SystemSid + "</UserId>", StringComparison.OrdinalIgnoreCase) >= 0; }

        /// <summary>True when the task exists and starts a copy of THIS exe. Anything else is put right here: the copy after an
        /// update or from another lab exe, and a task from 0.3.13 or older (one account only, started the exe where it lay).
        /// If that fails but the task there still has an exe to start, the answer is true all the same: it keeps working as it
        /// did, and false would make the caller switch reapply off. False: no task, or one whose exe is gone or another one.
        /// A newer copy stays: M-Helper can open the lab from it, and an update then lands there and not in the exe the user keeps.</summary>
        public static bool IsCurrent()
        {
            bool unsure; string xml, err;
            string exe = InstalledExe(out unsure, out xml);
            if (exe == null) return false;
            if (Same(exe, TaskExe) && ForEveryone(xml) && CopyOk()) return true;
            return Install(out err) || (Same(exe, TaskExe) || Same(exe, ExePath)) && File.Exists(exe);
        }

        /// <summary>The copy is protected and this exe, or a newer one.</summary>
        internal static bool CopyOk() { return Locked() && (CopyIsCurrent() || Version(TaskExe) > Version(ExePath)); }

        private static byte[] Bytes(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var m = new MemoryStream()) { f.CopyTo(m); return m.ToArray(); }
        }

        [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetMappedFileNameW(IntPtr process, IntPtr address, StringBuilder name, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, uint size, uint flags);

        /// <summary>The bytes of the exe this process runs. Not simply those at its path: a running exe can be renamed and another
        /// file put there, by whoever can write to the folder. Windows knows where the running one is now, also after a rename;
        /// both names are asked for while the file is held open, which keeps it from being renamed. Throws when they differ.</summary>
        private static byte[] Own()
        {
            using (var f = new FileStream(ExePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (Process p = Process.GetCurrentProcess())
            {
                const int size = 32768; var here = new StringBuilder(size); var running = new StringBuilder(size);
                if (GetFinalPathNameByHandleW(f.SafeFileHandle, here, size, 2) == 0 || GetMappedFileNameW(p.Handle, p.MainModule.BaseAddress, running, size) == 0 || !Same(here.ToString(), running.ToString()))   // 2 = as a device path, like the other one
                    throw new IOException("GpuCurveLab.exe was moved or replaced while it was open. Close the lab and open it again.");
                using (var m = new MemoryStream()) { f.CopyTo(m); return m.ToArray(); }
            }
        }

        private static bool CopyIsCurrent()
        {
            try { return Same(ExePath, TaskExe) || File.Exists(TaskExe) && Own().SequenceEqual(Bytes(TaskExe)); }
            catch { return false; }
        }

        /// <summary>null = not a .NET program, or not there (null &gt; anything is false).</summary>
        private static Version Version(string exe) { try { return AssemblyName.GetAssemblyName(exe).Version; } catch { return null; } }

        /// <summary>Nobody but administrators and Windows itself can change the folder and the copy in it, and nothing else is in
        /// there but what an update leaves (Updater): a .config or .dll next to the exe would run with it.</summary>
        private static bool Locked()
        {
            try { return Directory.GetFileSystemEntries(Dir).All(f => Regex.IsMatch(Path.GetFileName(f), @"^GpuCurveLab\.exe(\.new|\.download|(\.\d+)?\.old)?$", RegexOptions.IgnoreCase))
                && (new DirectoryInfo(Dir).Attributes & FileAttributes.ReparsePoint) == 0 && Locked(Directory.GetAccessControl(Dir)) && (!File.Exists(TaskExe) || Locked(File.GetAccessControl(TaskExe))); }
            catch { return false; }
        }

        private static bool Locked(FileSystemSecurity s)
        {
            var trusted = new[] { "S-1-5-32-544", SystemSid, "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" };   // the last: TrustedInstaller
            if (!trusted.Contains(s.GetOwner(typeof(SecurityIdentifier)).Value)) return false;
            // read and run only; the generic forms of those two (0xA0000000) show up in inherit-only entries
            const int harmless = unchecked((int)0xA0000000) | (int)(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
            return s.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .All(r => r.AccessControlType == AccessControlType.Deny || trusted.Contains(r.IdentityReference.Value) || ((int)r.FileSystemRights & ~harmless) == 0);
        }

        /// <summary>Puts a copy of this exe into Dir, which only administrators and SYSTEM may change: set outright, not
        /// inherited, and owned by Administrators (an owner can always change the rights, and that would be this user's
        /// programs that are not elevated). A folder of that name that is not Locked is moved aside. Throws when it can't.</summary>
        private static void PutCopy()
        {
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var rights = new DirectorySecurity();
            rights.SetOwner(admins); rights.SetAccessRuleProtection(true, false);
            rights.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            rights.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(SystemSid), FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            rights.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
            var own = new FileSecurity(); own.SetOwner(admins);
            // The copy itself was opened: it can't replace itself. After an update in there the new exe can belong to the user
            // (Windows decides who owns what an elevated program writes), and is then not trusted until it is put right here.
            if (Same(ExePath, TaskExe)) { Directory.SetAccessControl(Dir, rights); File.SetAccessControl(TaskExe, own); return; }
            byte[] exe = Own();
            if (Directory.Exists(Dir) && !Locked()) Directory.Move(Dir, Dir + " (not used, " + DateTime.UtcNow.Ticks + ")");
            if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir, rights);
            string tmp = TaskExe + ".new", old = TaskExe + "." + DateTime.UtcNow.Ticks + ".old";
            File.Delete(tmp);   // one left behind would keep its own rights
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(exe, 0, exe.Length); f.Flush(true); }
            File.SetAccessControl(tmp, own);
            bool had = File.Exists(TaskExe);
            if (had) File.Move(TaskExe, old);   // allowed while a reapply runs from it (60 s guard); deleting it is not
            try { File.Move(tmp, TaskExe); }
            catch { if (had) try { File.Move(old, TaskExe); } catch { } throw; }
            foreach (string f in Directory.GetFiles(Dir, "GpuCurveLab.exe.*.old")) try { File.Delete(f); } catch { }   // still running: next time
        }

        /// <summary>Deletes the copy when no task starts it: after Remove, and at the lab's start for one that could not go then
        /// (a reapply was running from it, or its crash guard removed the task). Can't tell = kept.</summary>
        public static void Tidy()
        {
            try
            {
                if (!Directory.Exists(Dir) || Same(ExePath, TaskExe)) return;
                bool unsure;
                if (InstalledExe(out unsure) != null || unsure || TrayTask.Any()) return;
                foreach (string f in Directory.GetFiles(Dir, "GpuCurveLab.exe*")) try { File.Delete(f); } catch { }
                Directory.Delete(Dir, false);
            }
            catch { }
        }

        public static bool Install(out string error) { return Create(Name, BuildXml(TaskExe), out error); }

        /// <summary>Makes a task that starts the copy, and the copy. Also for TrayTask.</summary>
        internal static bool Create(string name, string xml, out string error)
        {
            error = null;
            string tmp = Path.Combine(Path.GetTempPath(), "GpuCurveLab-task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                error = LabPaths.Secure(); if (error != null) return false;   // the task works with what is in there
                if (!CopyIsCurrent() || !Locked()) PutCopy();   // first, so the task never points at nothing
                File.WriteAllText(tmp, xml, Encoding.Unicode);
                // %TEMP% can be written by this user's programs that are NOT elevated, and schtasks registers what it reads
                // there to run with highest privileges. So the file is held open against writing, deleting and renaming
                // while schtasks reads it, and its bytes are compared with what was written first (audit FB-12).
                using (var hold = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    byte[] want = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml)).ToArray();
                    byte[] got = new byte[want.Length + 1];
                    int n = 0, r;
                    while (n < got.Length && (r = hold.Read(got, n, got.Length - n)) > 0) n += r;
                    if (n != want.Length || !want.SequenceEqual(got.Take(n))) { error = "the task file was changed by another program"; return false; }
                    string o;
                    if (Run("/Create /TN \"" + name + "\" /XML \"" + tmp + "\" /F", out o) != 0) { error = o.Trim(); return false; }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
            finally { try { File.Delete(tmp); } catch { } }
        }

        /// <summary>For the GPU info report. No path: an old task's can hold the user's name.</summary>
        public static string Describe()
        {
            bool unsure; string xml, exe = InstalledExe(out unsure, out xml);
            if (exe == null) return unsure ? "can't tell" : "none";
            return (ForEveryone(xml) ? "for every account" : "for one account (0.3.13 or older)") + ", starts " + (Same(exe, TaskExe) ? "the lab's protected copy" + (Locked() ? "" : " (its folder is NOT protected)") : "an exe outside Program Files\\GpuCurveLab Reapply")
                + (File.Exists(exe) ? "" : ", which is MISSING (antivirus?): open the lab to put it back");
        }

        public static void Remove()
        {
            string o;
            bool unsure;
            if (InstalledExe(out unsure) != null || unsure) Run("/Delete /TN \"" + Name + "\" /F", out o);
            Tidy();
        }
    }
}
