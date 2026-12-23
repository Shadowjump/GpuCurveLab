// Runs the loads and prints watts, so the load's strength is measured, not guessed. Never touches the curve.
// LoadWatt tune 0   (runs the auto-tune, saves nothing)
// LW_DUTY=0.5 sets the CUDA share in "both"; LW_INT the 3D intensity; LW_DONUT=1 the donut on a laptop too;
// LW_LOCK=2000 caps the clock (needs Administrator; unlocked at the end). The curve itself is never touched.
// LoadWatt fill seconds   (the scan's test load with its LoadFill controller; use with LW_LOCK as the clock under test)
// LW_START=1 begins at that heavy share, as after an easier step; LW_LOCK - 30 is then the clock it has to reach
// LoadWatt sweep seconds mv:mhz mv:mhz ...   (the scan's load on a flat curve per point, built as Apply builds it; WRITES THE CURVE,
// stock again at the end. Admin. A wrong result ends that point.)
// LoadWatt rescan 0 folder   (the real scan engine on folder\scan-journal.txt instead of the lab's own; the lab's profile and range. Admin.)
// LoadWatt curves seconds 0:0 mv:mhz ...   (each curve as Apply writes it, 0:0 = stock, under three fixed loads: light shader, check alone, donut;
// LW_SOAK=1: instead the loads change every 3-9 s, with idle moments, for the whole time. WRITES THE CURVE, stock at the end. Admin.)
// LoadWatt gl|cuda|both seconds [shells tex math texsize] [shot.png]
using System;
using System.Drawing;
using System.Threading;

namespace GpuLab
{
    internal static class LoadWatt
    {
        private static int Main(string[] a)
        {
            string mode = a[0]; int secs = int.Parse(a[1]);
            if (a.Length > 5 && mode != "sweep" && mode != "curves") { GlLoadForm.Shells = int.Parse(a[2]); GlLoadForm.FixedMix = new LoadMix { Tex = int.Parse(a[3]), Math = int.Parse(a[4]) }; GlLoadForm.TexSize = int.Parse(a[5]); }
            var nv = new Nvml(); CudaWorker c = null; GlLoad g = null;
            if (Environment.GetEnvironmentVariable("LW_DONUT") == "1") typeof(GlLoad).GetField("_flat", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).SetValue(null, 0);
            string lockErr; string lk = Environment.GetEnvironmentVariable("LW_LOCK");
            if (lk != null && !Nvml.LockMaxClock(int.Parse(lk), out lockErr)) { Console.WriteLine("lock: " + lockErr); return 1; }
            try {
            if (mode == "tune" && GlLoad.UseFlat) { Console.WriteLine("tune: this is a laptop GPU, the flat load has no mixes to tune"); return 1; }
            if (a.Length > 5 && mode != "sweep" && mode != "curves" && GlLoad.UseFlat) Console.WriteLine("note: laptop GPU, the flat load ignores the mix arguments");
            if (mode == "tune")
            {
                g = new GlLoad("LoadWatt"); g.Intensity = 1;
                var t = new LoadTuner(g, nv.PauseAtC());
                while (!g.Closed && g.Error == null) { Thread.Sleep(1000); if (t.Step(nv.Read())) break; }
                LoadMix m = t.Best;
                Console.WriteLine(t.Log + "\nbest: " + (m == null ? "none" : m.Tex + "/" + m.Math + " " + m.Watts.ToString("F0") + " W") + " " + g.Error);
                g.Close(); return 0;
            }
            if (mode == "fill") return Fill(nv, secs);
            if (mode == "sweep") return Sweep(nv, secs, a);
            if (mode == "curves") return Curves(nv, secs, a);
            if (mode == "rescan") return Rescan(a[2]);
            if (mode != "gl") { c = new CudaWorker(); if (!c.Open() || !c.Prepare()) { Console.WriteLine("cuda: " + (c.Error ?? c.LastCudaError)); return 1; } if (mode == "both") c.Duty = Environment.GetEnvironmentVariable("LW_DUTY") == null ? LoadFill.CheckShare : double.Parse(Environment.GetEnvironmentVariable("LW_DUTY"), System.Globalization.CultureInfo.InvariantCulture); c.Start(); }
            if (mode != "cuda") { g = new GlLoad("LoadWatt"); if (g.Error != null) { Console.WriteLine("gl: " + g.Error); return 1; } g.Intensity = Environment.GetEnvironmentVariable("LW_INT") == null ? 1 : double.Parse(Environment.GetEnvironmentVariable("LW_INT"), System.Globalization.CultureInfo.InvariantCulture); }
            DateTime t0 = DateTime.Now; double w = 0, maxW = 0, load = 0; int n = 0, temp = 0, mhz = 0, mv = 0; long f0 = 0; string why = "";
            while ((DateTime.Now - t0).TotalSeconds < secs)
            {
                Thread.Sleep(500);
                Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv();
                if (s.TempC >= 83) { Console.WriteLine("too hot"); break; }
                if (g != null && (g.Error != null || g.Closed)) { Console.WriteLine("gl stopped " + g.Error); break; }
                if (c != null && c.LastCudaError != null) { Console.WriteLine("cuda " + c.LastCudaError); break; }
                if ((DateTime.Now - t0).TotalSeconds < 5) { if (g != null) f0 = g.Frames; continue; }
                w += s.PowerW; maxW = Math.Max(maxW, s.PowerW); load += s.LoadPct; n++; temp = s.TempC; mhz = s.CoreMhz; mv = s.VoltageMv; why = Nvml.ReasonText(s.Reasons);
            }
            if (a.Length > 6)
                using (var b = new Bitmap(1300, 770)) { using (var gr = Graphics.FromImage(b)) gr.CopyFromScreen(System.Windows.Forms.Screen.PrimaryScreen.WorkingArea.Location, Point.Empty, b.Size); b.Save(a[6]); }
            Console.WriteLine("{0}: avg {1:F0} W max {2:F0} W load {3:F0}% {4} MHz {9} mV {5} C fps {6:F0} mismatches {7} [{8}]", string.Join(" ", a), w / Math.Max(1, n), maxW, load / Math.Max(1, n), mhz, temp,
                g == null ? 0 : (g.Frames - f0) / Math.Max(1.0, secs - 5), c == null ? 0 : c.Mismatches, why, mv);
            if (g != null) g.Close(); if (c != null) c.Dispose();
            return 0;
            } finally { if (lk != null) Nvml.UnlockClocks(); }
        }

        private static int Rescan(string dir)
        {
            UsualLoad u = UsualLoad.Parse(System.IO.File.ReadAllLines(System.IO.Path.Combine(LabPaths.Dir, "profile.txt")));
            System.Collections.Generic.List<CurvePoint> stock = NvCurve.Read();
            if (stock == null || stock.Exists(p => p.OffsetMhz != 0)) { Console.WriteLine("the curve is not stock"); return 1; }
            var plan = Smart.PlanScan(stock, u.Mv, LabSettings.LoadRange()); var j = new Journal(dir, false); j.Replay(plan, false);
            foreach (ScanPoint sp in plan) Console.WriteLine("{0} mV: {1}, passed {2}, confirmed {3}", sp.VoltageMv, sp.State, sp.PassMhz, sp.ConfirmedMhz);
            var e = new ScanEngine(j, plan) { TypicalMv = u.Mv, TypicalMhz = u.Mhz, RangeText = "LoadWatt rescan", IdleTempC = 43, Usual = u, MarginMhz = LabSettings.LoadMarginMhz() };
            e.Status += m => { Console.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + m); Console.Out.Flush(); };
            e.Start(); while (e.Running) Thread.Sleep(500);
            foreach (ScanPoint sp in plan) Console.WriteLine("{0} mV: {1} {2}, share {3:F2}, cold {4} {5}", sp.VoltageMv, sp.State, sp.StableMhz, sp.LoadShare, sp.ColdMhz, sp.ColdReached);
            return 0;
        }

        private static int Curves(Nvml nv, int secs, string[] a)
        {
            bool soak = Environment.GetEnvironmentVariable("LW_SOAK") != null;
            if (!NvCurve.ResetToStock()) { Console.WriteLine("no curve access: " + NvCurve.LastError); return 1; }
            var c = new CudaWorker(); GlLoad g = null; int bad = 0;
            try
            {
                if (!c.Open() || !c.Prepare()) { Console.WriteLine("cuda: " + (c.Error ?? c.LastCudaError)); return 1; }
                g = new GlLoad("LoadWatt curves", true); if (g.Error != null) { Console.WriteLine("gl: " + g.Error); return 1; }
                // name, light shader, 3D share, check share
                var loads = new[] { new object[] { "light shader", true, 1.0, 0.2 }, new object[] { "check alone", false, 0.05, 1.0 }, new object[] { "donut", false, 1.0, 0.2 }, new object[] { "idle", true, 0.05, 0.05 }, new object[] { "half", true, 0.4, 0.2 } };
                Action<int> set = i => { g.Light = (bool)loads[i][1]; g.Intensity = (double)loads[i][2]; c.Duty = (double)loads[i][3]; };
                set(1); c.Start(); Thread.Sleep(20000);
                for (int k = 2; k < a.Length; k++)
                {
                    int mv = int.Parse(a[k].Split(':')[0]), mhz = int.Parse(a[k].Split(':')[1]); string problem = null;
                    if (mv == 0) { NvCurve.ResetToStock(); Nvml.UnlockClocks(); }
                    else if (!CurveApply.Write(new SavedCurve { Mv = mv, Mhz = mhz, Margin = 15 }, null, out problem)) { Console.WriteLine(a[k] + " not applied: " + problem); bad++; continue; }
                    var rnd = new Random(1); int now = soak ? 2 : 0, n = soak ? 1 : 3; DateTime next = DateTime.MinValue;
                    for (int l = 0; l < n; l++)
                    {
                        set(soak ? now : l); System.Threading.Interlocked.Exchange(ref c.Mismatches, 0);
                        var S = new System.Collections.Generic.List<Sample>(); DateTime t0 = DateTime.Now; string end = "ok"; int maxC = 0, top = 0;
                        while ((DateTime.Now - t0).TotalSeconds < secs)
                        {
                            Thread.Sleep(500); Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv(); maxC = Math.Max(maxC, s.TempC); top = Math.Max(top, s.CoreMhz);
                            if ((DateTime.Now - t0).TotalSeconds > 5) S.Add(s);
                            if (soak && DateTime.Now > next) { now = rnd.Next(5); set(now); next = DateTime.Now.AddSeconds(rnd.Next(3, 10)); }
                            if (c.LastCudaError != null || g.Error != null || g.Closed) { end = "LOAD STOPPED " + c.LastCudaError + g.Error; break; }
                            if (c.Mismatches > 0) { end = "WRONG RESULT after " + (int)(DateTime.Now - t0).TotalSeconds + " s"; break; }
                            if (s.TempC >= 88) { end = "too hot"; break; }
                        }
                        if (end != "ok") bad++;
                        Console.WriteLine("{0,-9} {1,-12} {2} MHz (top {3}) @ {4} mV, {5:F0} W, max {6} C, {7}", mv == 0 ? "stock" : a[k], soak ? "soak" : loads[l][0], Profile.Median(S.ConvertAll(x => x.CoreMhz)), top,
                            Profile.Median(S.ConvertAll(x => x.VoltageMv)), Profile.MedianD(S.ConvertAll(x => x.PowerW)), maxC, end);
                        Console.Out.Flush(); if (end.StartsWith("LOAD")) return 2;
                    }
                }
                return bad;
            }
            finally { NvCurve.ResetToStock(); Nvml.UnlockClocks(); LabMark.Note(); if (g != null) g.Close(); c.Dispose(); }
        }

        private static int Sweep(Nvml nv, int secs, string[] a)
        {
            if (!NvCurve.ResetToStock()) { Console.WriteLine("no curve access: " + NvCurve.LastError); return 1; }
            var c = new CudaWorker(); GlLoad g = null;
            try
            {
                if (!c.Open() || !c.Prepare()) { Console.WriteLine("cuda: " + (c.Error ?? c.LastCudaError)); return 1; }
                g = new GlLoad("LoadWatt sweep", true); if (g.Error != null) { Console.WriteLine("gl: " + g.Error); return 1; }
                var fill = new LoadFill(); int pause = nv.PauseAtC();
                Action set = delegate { c.Duty = fill.CheckDuty; g.Light = fill.Light; g.Intensity = fill.Draw; };
                set(); c.Start(); Thread.Sleep(25000);   // out of the driver's low start-up clock
                for (int k = 2; k < a.Length; k++)
                {
                    int mv = int.Parse(a[k].Split(':')[0]), mhz = int.Parse(a[k].Split(':')[1]);
                    NvCurve.ResetToStock(); Thread.Sleep(300);
                    var stock = NvCurve.Read(); var plan = CurveApply.LoadPlan(stock); int lo, hi; NvCurve.CoreRange(out lo, out hi);
                    var off = Smart.Flatten(stock, mv, mhz, plan, 0); Smart.Clamp(off, lo, hi); string e;
                    if (!NvCurve.WriteOffsets(off, true)) { Console.WriteLine("write: " + NvCurve.LastError); return 1; }
                    Nvml.LockMaxClock(mhz, out e);
                    System.Threading.Interlocked.Exchange(ref c.Mismatches, 0); fill.NewStep(mhz - 30); set();
                    var S = new System.Collections.Generic.List<Sample>(); var F = new System.Collections.Generic.List<double>(); ulong why = 0; int again = 0;
                    DateTime t0 = DateTime.Now; string end = "";
                    while ((DateTime.Now - t0).TotalSeconds < secs)
                    {
                        Thread.Sleep(500); Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv();
                        if ((DateTime.Now - t0).TotalSeconds > 4) { S.Add(s); F.Add(fill.Fill); why |= s.Reasons; }
                        if (s.TempC >= 86) { end = "too hot"; break; }
                        if (c.LastCudaError != null || g.Error != null || g.Closed) { end = "load stopped " + c.LastCudaError + g.Error; break; }
                        if (c.Mismatches > 0) { end = "WRONG RESULT after " + (int)(DateTime.Now - t0).TotalSeconds + " s"; break; }
                        if (Environment.GetEnvironmentVariable("LW_V") != null && S.Count % 8 == 1)
                        {
                            var now = NvCurve.Read(); var at = Smart.Anchor(now, mv); var b0 = Smart.Anchor(stock, mv); var top = now[now.Count - 1];
                            Console.WriteLine("   {0} C {1:F0} W share {2:F2}: ran {3} @ {4} mV | anchor {5} mV now {6} (base {7}, was {8}) | top now {9}", s.TempC, s.PowerW, fill.Fill, s.CoreMhz, s.VoltageMv, at.VoltageMv, at.FreqMhz, at.BaseMhz, b0.BaseMhz, top.FreqMhz);
                        }
                        if (fill.Tick(s, pause)) { set(); if (fill.StartOver) { again++; t0 = DateTime.Now; S.Clear(); F.Clear(); why = 0; } }
                    }
                    if (S.Count == 0) { Console.WriteLine(a[k] + " " + end); if (end.Length > 0) break; continue; }
                    Console.WriteLine("{0} mV {1} MHz: ran {2} MHz @ {3} mV, {4:F0} W, busy {5}%, share {6:F2} (check {7:F0}%), {8} C, restarts {9} [{10}] {11}{12}", mv, mhz,
                        Profile.Median(S.ConvertAll(x => x.CoreMhz)), Profile.Median(S.ConvertAll(x => x.VoltageMv)), Profile.MedianD(S.ConvertAll(x => x.PowerW)), Profile.Median(S.ConvertAll(x => x.LoadPct)),
                        Profile.MedianD(F), 100 * c.Duty, S[S.Count - 1].TempC, again, Nvml.ReasonText(why & ~0x401UL), Profile.Median(S.ConvertAll(x => x.CoreMhz)) >= mhz - 30 ? "REACHED " : "not reached ", end);
                    Console.Out.Flush();
                    if (end.StartsWith("load stopped") || end == "too hot") break;
                }
                return 0;
            }
            finally { NvCurve.ResetToStock(); Nvml.UnlockClocks(); if (g != null) g.Close(); c.Dispose(); }
        }

        /// <summary>The scan's load: heavy donut at the LoadFill share, the CUDA check filling the rest (as ScanEngine.SetLoad).</summary>
        private static int Fill(Nvml nv, int secs)
        {
            var c = new CudaWorker(); if (!c.Open() || !c.Prepare()) { Console.WriteLine("cuda: " + (c.Error ?? c.LastCudaError)); return 1; }
            var g = new GlLoad("LoadWatt fill", true); if (g.Error != null) { Console.WriteLine("gl: " + g.Error); return 1; }
            var fill = new LoadFill(); int pause = nv.PauseAtC();
            Action set = delegate { c.Duty = fill.CheckDuty; g.Light = fill.Light; g.Intensity = fill.Draw; };
            c.Start(); string ls = Environment.GetEnvironmentVariable("LW_START"), lk = Environment.GetEnvironmentVariable("LW_LOCK");
            if (ls != null) typeof(LoadFill).GetProperty("Fill").SetValue(fill, double.Parse(ls, System.Globalization.CultureInfo.InvariantCulture), null);
            fill.NewStep(ls != null && lk != null ? int.Parse(lk) - 30 : 0); set();
            DateTime t0 = DateTime.Now; int tick = 0;
            while ((DateTime.Now - t0).TotalSeconds < secs)
            {
                Thread.Sleep(500); tick++;
                Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv();
                if (s.TempC >= 85) { Console.WriteLine("too hot"); break; }
                if (g.Error != null || g.Closed || c.LastCudaError != null) { Console.WriteLine("load stopped " + g.Error + c.LastCudaError); break; }
                if (fill.Tick(s, pause)) { set(); if (fill.StartOver) Console.WriteLine("step starts over"); }
                if (tick % 4 == 0) Console.WriteLine("{0,3:F0} s  heavy {1,3:F0}%  {2,4:F0} W of {3:F0}  {4} MHz  {5} mV  {6} C  [{7}]", (DateTime.Now - t0).TotalSeconds, 100 * fill.Fill, s.PowerW, s.PowerLimitW, s.CoreMhz, s.VoltageMv, s.TempC, Nvml.ReasonText(s.Reasons & ~0x400UL));
            }
            Console.WriteLine("mismatches " + c.Mismatches);
            g.Close(); c.Dispose(); return 0;
        }
    }
}
