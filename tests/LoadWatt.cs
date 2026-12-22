// Runs the loads and prints watts, so the load's strength is measured, not guessed. Never touches the curve.
// LoadWatt tune 0   (runs the auto-tune, saves nothing)
// LW_DUTY=0.5 sets the CUDA share in "both"; LW_INT the 3D intensity; LW_DONUT=1 the donut on a laptop too;
// LW_LOCK=2000 caps the clock (needs Administrator; unlocked at the end). The curve itself is never touched.
// LoadWatt fill seconds   (the scan's test load with its LoadFill controller; use with LW_LOCK as the clock under test)
// LW_START=1 begins at that heavy share, as after an easier step; LW_LOCK - 30 is then the clock it has to reach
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
            if (a.Length > 5) { GlLoadForm.Shells = int.Parse(a[2]); GlLoadForm.FixedMix = new LoadMix { Tex = int.Parse(a[3]), Math = int.Parse(a[4]) }; GlLoadForm.TexSize = int.Parse(a[5]); }
            var nv = new Nvml(); CudaWorker c = null; GlLoad g = null;
            if (Environment.GetEnvironmentVariable("LW_DONUT") == "1") typeof(GlLoad).GetField("_flat", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).SetValue(null, 0);
            string lockErr; string lk = Environment.GetEnvironmentVariable("LW_LOCK");
            if (lk != null && !Nvml.LockMaxClock(int.Parse(lk), out lockErr)) { Console.WriteLine("lock: " + lockErr); return 1; }
            try {
            if (mode == "tune" && GlLoad.UseFlat) { Console.WriteLine("tune: this is a laptop GPU, the flat load has no mixes to tune"); return 1; }
            if (a.Length > 5 && GlLoad.UseFlat) Console.WriteLine("note: laptop GPU, the flat load ignores the mix arguments");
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

        /// <summary>The scan's load: heavy donut at the LoadFill share, the CUDA check filling the rest (as ScanEngine.SetLoad).</summary>
        private static int Fill(Nvml nv, int secs)
        {
            var c = new CudaWorker(); if (!c.Open() || !c.Prepare()) { Console.WriteLine("cuda: " + (c.Error ?? c.LastCudaError)); return 1; }
            var g = new GlLoad("LoadWatt fill", true); if (g.Error != null) { Console.WriteLine("gl: " + g.Error); return 1; }
            var fill = new LoadFill(); int pause = nv.PauseAtC();
            Action set = delegate { c.Duty = fill.CheckDuty; g.Intensity = fill.Donut; };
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
