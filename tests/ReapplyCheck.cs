// Checks of "Reapply at startup / wake" that need no GPU: the task's XML, telling an old single-account task from the new
// one, gpu-curve.txt's guard marker, telling a normal shutdown from a crash, and the task's protected copy of the exe (in a
// folder under %TEMP%, with a stand-in for schtasks; needs administrator rights, else skipped). No task, no lab data.
// Run by tests\run.ps1. "ReapplyCheck since 2026-12-18T00:19:50" shows what this PC's own event log gives for a guard
// window that began then (local time).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml;

namespace GpuLab
{
    internal static class ReapplyCheck
    {
        private static int _bad;
        private static void Is(string what, object got, object want)
        {
            bool ok = Equals(got, want); if (!ok) _bad++;
            Console.WriteLine((ok ? "  ok   " : "  BAD  ") + what + ": " + got + (ok ? "" : "  (want " + want + ")"));
        }

        // ----- the copy the task starts -----
        private static string _task; private static bool _refuse;   // the stand-in's one task (null = none); it refuses to create

        private static KeyValuePair<int, string> Sch(string args)
        {
            if (args.StartsWith("/Query")) return _task == null ? new KeyValuePair<int, string>(1, "no task") : new KeyValuePair<int, string>(0, _task);
            if (args.StartsWith("/Delete")) { _task = null; return new KeyValuePair<int, string>(0, ""); }
            if (_refuse) return new KeyValuePair<int, string>(1, "refused");
            int i = args.IndexOf("/XML \"") + 6; string p = args.Substring(i, args.IndexOf('"', i) - i);
            using (var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (var r = new StreamReader(f, Encoding.Unicode)) _task = r.ReadToEnd();
            return new KeyValuePair<int, string>(0, "");
        }

        private static string Old(string exe) { return "<UserId>S-1-5-21-1-2-3-1001</UserId><Command>" + exe + "</Command>"; }
        private static bool Fresh() { return File.Exists(StartupTask.TaskExe) && File.ReadAllBytes(StartupTask.TaskExe).SequenceEqual(File.ReadAllBytes(Process.GetCurrentProcess().MainModule.FileName)); }

        /// <summary>Who may change it, and who owns it, beside Administrators and SYSTEM. "" = nobody.</summary>
        private static string Others(FileSystemSecurity s)
        {
            const FileSystemRights change = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            var ok = new[] { "S-1-5-32-544", "S-1-5-18" };
            var l = s.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Where(r => r.AccessControlType == AccessControlType.Allow && ((r.FileSystemRights & change) != 0 || (int)r.FileSystemRights < 0 || ((int)r.FileSystemRights & 0x50000000) != 0))
                .Select(r => r.IdentityReference.Value).ToList();
            l.Add(s.GetOwner(typeof(SecurityIdentifier)).Value);
            return string.Join(",", l.Where(x => !ok.Contains(x)).Distinct().ToArray());
        }

        private static void Copy()
        {
            using (WindowsIdentity me = WindowsIdentity.GetCurrent()) if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) { Console.WriteLine("  SKIPPED: the task's copy (needs administrator rights)"); return; }
            Is("copy: where", StartupTask.TaskExe, Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ?? "", @"GpuCurveLab Reapply\GpuCurveLab.exe"));
            string top = Path.Combine(Path.GetTempPath(), "GpuCurveLab-copy-" + Guid.NewGuid().ToString("N")), mine = Process.GetCurrentProcess().MainModule.FileName, err;
            StartupTask.Name = "GpuCurveLab Reapply CHECK"; StartupTask.FakeSchtasks = Sch; StartupTask.Dir = Path.Combine(top, "x y");
            string exe = StartupTask.TaskExe; Directory.CreateDirectory(top); Process run = null;
            try
            {
                Is("copy: no task", StartupTask.IsCurrent() + " " + Directory.Exists(StartupTask.Dir), "False False");
                Is("copy: ticked", StartupTask.Install(out err) + " " + err, "True "); Is("  the task starts it", StartupTask.InstalledExe(), exe); Is("  same file as this exe", Fresh(), true); Is("  current", StartupTask.IsCurrent(), true);
                Is("  others who can change the folder", Others(Directory.GetAccessControl(StartupTask.Dir)), ""); Is("  others who can change the file", Others(File.GetAccessControl(exe)), "");
                Is("  (this check sees an open folder)", Others(Directory.GetAccessControl(top)) != "", true);
                File.WriteAllText(exe, "older"); Is("copy: after an update", StartupTask.IsCurrent() + " " + Fresh(), "True True");
                File.Delete(exe); Is("copy: was deleted", StartupTask.IsCurrent() + " " + Fresh(), "True True");
                _refuse = true; File.WriteAllText(exe, "older"); Is("copy: refreshed although the task can't be written", StartupTask.IsCurrent() + " " + Fresh(), "True True"); _refuse = false;
                _task = Old(mine); Is("task of 0.3.13: replaced", StartupTask.IsCurrent() + " " + StartupTask.InstalledExe() + " " + StartupTask.ForEveryone(_task), "True " + exe + " True");
                _task = Old(mine); _refuse = true; Is("  can't be: it stays, reapply stays on", StartupTask.IsCurrent() + " " + StartupTask.InstalledExe(), "True " + mine);
                _task = Old(@"C:\gone\GpuCurveLab.exe"); Is("  can't be, and its exe is not this one", StartupTask.IsCurrent(), false); _refuse = false;
                Is("task of an exe that was moved", StartupTask.IsCurrent() + " " + StartupTask.InstalledExe(), "True " + exe);
                // the lab was opened from its copy (M-Helper does) and updated there: the older exe the user keeps must not undo that
                Action<IdentityReference> owner = o => { var fs = new FileSecurity(); fs.SetOwner(o); File.SetAccessControl(exe, fs); };
                Action<string> make = v => { var n = new System.Reflection.AssemblyName("GpuCurveLab") { Version = new Version(v) }; var ab = AppDomain.CurrentDomain.DefineDynamicAssembly(n, System.Reflection.Emit.AssemblyBuilderAccess.Save, top);
                    string f = Guid.NewGuid().ToString("N") + ".exe"; ab.DefineDynamicModule("m", f); ab.Save(f); File.Delete(exe); File.Copy(Path.Combine(top, f), exe); owner(new SecurityIdentifier("S-1-5-32-544")); };
                make("9.0.0.0"); byte[] newer = File.ReadAllBytes(exe); Is("copy: newer than this exe, kept", StartupTask.IsCurrent() + " " + File.ReadAllBytes(exe).SequenceEqual(newer), "True True");
                Is("  ticked again: this exe after all", StartupTask.Install(out err) + " " + Fresh(), "True True");
                make("0.1.0.0"); Is("copy: older than this exe, refreshed", StartupTask.IsCurrent() + " " + Fresh(), "True True");
                // the lab running from the copy: it can neither replace nor delete itself, and says nothing is wrong
                using (WindowsIdentity me = WindowsIdentity.GetCurrent()) owner(me.User); Is("copy: belongs to the user after an update in place", Others(File.GetAccessControl(exe)) != "", true);
                using (Process own = Process.Start(new ProcessStartInfo(exe, "own \"" + StartupTask.Dir + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
                { string said = own.StandardOutput.ReadToEnd().Trim(); own.WaitForExit(); Is("copy: opened itself: tick, current, untick", said, "True True True True"); Is("  belongs to Administrators again", Others(File.GetAccessControl(exe)), ""); }
                Is("  still there, then tidied by the user's own exe", Fresh(), true); _task = null; StartupTask.Tidy(); Is("  gone", Directory.Exists(StartupTask.Dir), false);
                // a folder of that name others can write to, with something planted in it
                Directory.CreateDirectory(StartupTask.Dir); File.WriteAllText(exe + ".config", "planted"); File.Copy(mine, exe);
                Is("folder others can change: not used", StartupTask.Install(out err) + " " + Fresh() + " " + File.Exists(exe + ".config") + " " + Others(Directory.GetAccessControl(StartupTask.Dir)) + Others(File.GetAccessControl(exe)), "True True False ");
                Is("  moved aside, not deleted", Directory.GetDirectories(top, "x y (not used*").Count(x => File.Exists(Path.Combine(x, "GpuCurveLab.exe.config"))), 1);
                var open = new FileSecurity(); open.SetSecurityDescriptorSddlForm("O:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;0x1301bf;;;AU)"); File.SetAccessControl(exe, open);
                Is("file others can change: replaced", StartupTask.IsCurrent() + " " + Fresh() + " " + Others(File.GetAccessControl(exe)), "True True ");
                byte[] same = File.ReadAllBytes(exe); DateTime made = File.GetCreationTimeUtc(exe); StartupTask.IsCurrent(); Is("nothing to do: left alone", File.GetCreationTimeUtc(exe) == made && Directory.GetDirectories(top).Length == 3, true);
                // a reapply runs from the copy (its 60 s guard) while an updated lab opens, then the box is unticked
                File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe, true);
                run = Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
                Is("copy: in use, refreshed all the same", StartupTask.IsCurrent() + " " + Fresh() + " " + !run.HasExited, "True True True");
                StartupTask.Tidy(); Is("copy: kept while there is a task", Fresh(), true);
                StartupTask.Remove(); Is("unticked: task and copy gone, only what runs is left", (_task == null) + " " + File.Exists(exe) + " " + Directory.GetFiles(StartupTask.Dir).Length, "True False 1");
                run.Kill(); run.WaitForExit(); StartupTask.Tidy(); Is("  gone at the next start", Directory.Exists(StartupTask.Dir), false);
                _refuse = true; Is("copy: no task could be made", StartupTask.Install(out err) + " " + err, "False refused"); StartupTask.Tidy(); Is("  nothing left behind", Directory.Exists(StartupTask.Dir), false);
            }
            finally { try { if (run != null && !run.HasExited) { run.Kill(); run.WaitForExit(); } } catch { } try { Directory.Delete(top, true); } catch { } }
        }

        private static int Main(string[] a)
        {
            if (a.Length == 2 && a[0] == "own")   // started from the copy by Copy()
            {
                string e; StartupTask.Name = "GpuCurveLab Reapply CHECK"; StartupTask.FakeSchtasks = Sch; StartupTask.Dir = a[1];
                bool tick = StartupTask.Install(out e), cur = StartupTask.IsCurrent(); StartupTask.Remove();
                Console.WriteLine(tick + " " + cur + " " + (_task == null) + " " + File.Exists(StartupTask.TaskExe)); return 0;
            }
            if (a.Length == 2 && a[0] == "since")
            {
                var w = new SavedCurve { Pending = true, PendingAt = DateTime.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime() };
                Console.WriteLine(a[1] + ": events " + string.Join(",", CurveStore.StartsAndStops(w.PendingAt)) + " -> " + (CurveStore.EndedByShutdown(w) ? "normal shutdown" : "crash"));
                return 0;
            }

            const string exe = @"C:\Games & Tools\Curve Lab\GpuCurveLab.exe";
            string xml = StartupTask.BuildXml(exe);
            var d = new XmlDocument(); d.LoadXml(xml);
            var ns = new XmlNamespaceManager(d.NameTable); ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
            Func<string, string> at = q => { XmlNode n = d.SelectSingleNode("//t:" + q, ns); return n == null ? null : n.InnerText; };
            Is("task: any account's sign-in", d.SelectNodes("//t:LogonTrigger", ns).Count + " / " + d.SelectNodes("//t:LogonTrigger/t:UserId", ns).Count, "1 / 0");
            Is("task: wake trigger", d.SelectNodes("//t:EventTrigger", ns).Count, 1);
            Is("task: runs as SYSTEM", at("Principal/t:UserId"), "S-1-5-18");
            Is("task: run level (M-Helper looks for it)", xml.Contains("<RunLevel>HighestAvailable</RunLevel>"), true);
            Is("task: a second run waits for the first", at("MultipleInstancesPolicy"), "Queue");
            Is("task: exe", at("Command"), exe);
            Is("task: arguments", at("Arguments"), "--reapply");
            Is("new task is for everyone", StartupTask.ForEveryone(xml), true);
            Is("task of 0.3.13 is not", StartupTask.ForEveryone("<LogonTrigger><UserId>PC\\Me</UserId></LogonTrigger><Principal id=\"Author\"><UserId>S-1-5-21-1-2-3-1001</UserId>" +
                "<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal>"), false);

            var t = new DateTime(2026, 12, 24, 1, 2, 3, DateTimeKind.Utc).AddTicks(4567);
            var c = new SavedCurve { Mv = 910, Mhz = 2745, Auto = true, Pending = true, PendingAt = t, MemMhz = 500, Margin = 30, Note = "a = b" };
            c.Lowered[885] = 2700;
            Func<SavedCurve, SavedCurve> back = s => CurveStore.Parse(CurveStore.Text(s).Split(new[] { "\r\n" }, StringSplitOptions.None));
            SavedCurve r = back(c);
            Is("file: marker time", r.PendingAt.ToString("o"), t.ToString("o"));
            Is("file: the rest", r.Mv + " " + r.Mhz + " " + r.Auto + " " + r.Pending + " " + r.MemMhz + " " + r.Margin + " " + r.Note + " " + r.Lowered[885], "910 2745 True True 500 30 a = b 2700");
            c.Pending = false; c.PendingAt = DateTime.MinValue;
            Is("file: no marker, no time line", CurveStore.Text(c).Contains("pendingat"), false);
            SavedCurve old = CurveStore.Parse(new[] { "mv=910", "mhz=2745", "auto=True", "pending=True" });
            Is("file of 0.3.13: marker without a time", old.Pending + " " + (old.PendingAt == DateTime.MinValue), "True True");
            Is("  counts as a crash, as before", CurveStore.EndedByShutdown(old), false);
            Is("no file", CurveStore.Parse(null).Auto, false);

            Is("shutdown, start", CurveStore.FirstIsShutdown(new[] { 13, 12 }), true);
            Is("crash, start", CurveStore.FirstIsShutdown(new[] { 12 }), false);
            Is("crash, start, then a normal shutdown", CurveStore.FirstIsShutdown(new[] { 12, 13 }), false);
            Is("nothing in the log", CurveStore.FirstIsShutdown(new int[0]), false);
            Is("this PC's log, from now on", CurveStore.StartsAndStops(DateTime.UtcNow).Count, 0);
            Copy();
            Console.WriteLine(_bad == 0 ? "REAPPLY OK" : _bad + " BAD");
            return _bad == 0 ? 0 : 1;
        }
    }
}
