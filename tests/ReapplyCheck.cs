// Checks of "Reapply at startup / wake" that need no GPU: the task's XML, telling an old single-account task from the new
// one, gpu-curve.txt's guard marker, and telling a normal shutdown from a crash. Writes nothing: no task, no lab data.
// Run by tests\run.ps1. "ReapplyCheck since 2026-12-18T00:19:50" shows what this PC's own event log gives for a guard
// window that began then (local time).
using System;
using System.Linq;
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

        private static int Main(string[] a)
        {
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
            Console.WriteLine(_bad == 0 ? "REAPPLY OK" : _bad + " BAD");
            return _bad == 0 ? 0 : 1;
        }
    }
}
