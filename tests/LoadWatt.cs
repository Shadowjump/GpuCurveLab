// Runs the loads and prints watts, so the load's strength is measured, not guessed. Never touches the curve.
// LoadWatt tune 0   (runs the auto-tune, saves nothing)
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
            if (mode != "gl") { c = new CudaWorker(); if (!c.Open() || !c.Prepare()) { Console.WriteLine("cuda: " + (c.Error ?? c.LastCudaError)); return 1; } if (mode == "both") c.Duty = ScanEngine.CheckShare; c.Start(); }
            if (mode != "cuda") { g = new GlLoad("LoadWatt"); if (g.Error != null) { Console.WriteLine("gl: " + g.Error); return 1; } g.Intensity = Environment.GetEnvironmentVariable("LW_INT") == null ? 1 : double.Parse(Environment.GetEnvironmentVariable("LW_INT"), System.Globalization.CultureInfo.InvariantCulture); }
            DateTime t0 = DateTime.Now; double w = 0, maxW = 0, load = 0; int n = 0, temp = 0, mhz = 0, mv = 0; long f0 = 0; string why = "";
            while ((DateTime.Now - t0).TotalSeconds < secs)
            {
                Thread.Sleep(500);
                Sample s = nv.Read();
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
        }
    }
}
