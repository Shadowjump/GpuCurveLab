using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace GpuLab
{
    /// <summary>
    /// The scheduled task behind "Reapply at startup / wake": runs "GpuCurveLab.exe --reapply" when anyone signs in and
    /// when Windows comes back from sleep. It exists only while the tick box is on; nothing is installed otherwise.
    /// It runs as SYSTEM (issue 5): the curve belongs to the GPU, not to a user, and up to 0.3.13 the task ran only for the
    /// account that ticked the box. A standard account could not run it itself: the exe needs administrator rights.
    /// Wake triggers (System log): Power-Troubleshooter 1 = resume from S3 sleep / hibernate, Kernel-Power 507 =
    /// leaving Modern Standby. A PC logs one or the other; the reapply itself does nothing if the curve is still there.
    /// </summary>
    internal static class StartupTask
    {
        public const string Name = "GpuCurveLab Reapply";
        private const string SystemSid = "S-1-5-18";

        private static string ExePath { get { return Process.GetCurrentProcess().MainModule.FileName; } }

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

        private static int Run(string args, out string output)
        {
            output = "";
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

        /// <summary>True when the task exists and starts THIS exe (a moved / replaced copy needs Install again). A task from
        /// 0.3.13 or older is replaced here by one for every account. If that fails the answer is still true: the old task
        /// keeps working for its own account, and false would make the caller switch reapply off.</summary>
        public static bool IsCurrent()
        {
            bool unsure; string xml, err;
            string exe = InstalledExe(out unsure, out xml);
            if (exe == null || !string.Equals(exe, ExePath, StringComparison.OrdinalIgnoreCase)) return false;
            if (!ForEveryone(xml)) Install(out err);
            return true;
        }

        public static bool Install(out string error)
        {
            error = null;
            string tmp = Path.Combine(Path.GetTempPath(), "GpuCurveLab-task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                string xml = BuildXml(ExePath);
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
                    if (Run("/Create /TN \"" + Name + "\" /XML \"" + tmp + "\" /F", out o) != 0) { error = o.Trim(); return false; }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
            finally { try { File.Delete(tmp); } catch { } }
        }

        public static void Remove()
        {
            string o;
            bool unsure;
            if (InstalledExe(out unsure) != null || unsure) Run("/Delete /TN \"" + Name + "\" /F", out o);
        }
    }
}
