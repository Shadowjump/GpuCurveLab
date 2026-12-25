using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;

namespace GpuLab
{
    /// <summary>The game scene on its own. No arguments = benchmark. Changes nothing on the GPU.
    /// --stress [--seconds N] | --sheet file (12 pictures of the camera's turn) | --shot file --at T | --window --res WxH --q tex,ao,shadow,fog,rays,steps,shadow size</summary>
    internal static class GameBench
    {
        [STAThread]
        private static int Main(string[] a)
        {
            Func<string, string, string> arg = (n, d) => { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; };
            string[] r = arg("--res", "2560x1440").Split('x'); var q = new GameQuality(); int w = int.Parse(r[0]), h = int.Parse(r[1]); string qs = arg("--q", null), sheet = arg("--sheet", null), shot = arg("--shot", null);
            if (qs != null) { int[] v = qs.Split(',').Select(int.Parse).ToArray(); q.TexLayers = v[0]; q.AoSamples = v[1]; q.ShadowTaps = v[2]; q.FogSteps = v[3]; q.SsrRays = v[4]; q.SsrSteps = v[5]; if (v.Length > 6) q.ShadowSize = v[6]; }
            try
            {
                if (sheet != null || shot != null)
                {
                    using (var f = new GameForm(false))
                    {
                        f.Show(); f.Start(w, h, q); int n = sheet != null ? 12 : 1;
                        using (var all = new Bitmap(4 * 640, 3 * 360)) using (Graphics g = Graphics.FromImage(all))
                        {
                            for (int k = 0; k < n; k++)
                            {
                                double t = sheet != null ? k * GameScene.Lap / n : double.Parse(arg("--at", "1")); f.Scene.Cut(); for (int i = 0; i < 24; i++) f.Frame(t + i / 60.0);
                                string file = shot ?? sheet + ".tmp"; f.Scene.Save(file); if (sheet == null) break;
                                using (var one = new Bitmap(file)) g.DrawImage(one, k % 4 * 640, k / 4 * 360, 640, 360); System.IO.File.Delete(file);
                            }
                            if (sheet != null) all.Save(sheet, ImageFormat.Png);
                        }
                        Console.WriteLine("{0:N0} triangles, gl error 0x{1:X}", f.Scene.Triangles, Gl.glGetError());
                    }
                    return 0;
                }
                using (var nv = new Nvml())
                {
                    var run = new GameRun { Benchmark = Array.IndexOf(a, "--stress") < 0, StressSeconds = double.Parse(arg("--seconds", "0")), Full = Array.IndexOf(a, "--window") < 0, W = w, H = h, Quality = q }; run.Run(nv);
                    Console.WriteLine("RESULT {0} {1} | {2:F1} FPS, slowest 1% {3:F1} | {4:F0} W | {5:F0} MHz @ {6:F0} mV | load {7:F0}% | {8:F0} C | held back by: {9} | ran {10:F0} s, warm-up {11:F0} s, temperature first held at {12:F0} s", run.Benchmark && run.Finished ? "score " + run.Score : "no score", run.Stopped, run.Fps, run.Low1,
                        run.Median(s => s.PowerW), run.Median(s => s.CoreMhz), run.Median(s => s.VoltageMv), run.Median(s => s.LoadPct), run.Measured.Count == 0 ? 0 : run.Measured.Max(s => s.TempC),
                        run.Measured.Count == 0 ? "-" : Nvml.ReasonText(run.Measured.GroupBy(s => s.Reasons & ~0x400UL).OrderByDescending(g => g.Count()).First().Key), run.RanSeconds, run.WarmSeconds, run.SteadyAt);
                    Console.WriteLine("memory: median {0:F0} MHz, average {1:F0} MHz, slowed {2:F0}% of the time, {3} lap(s)", run.Median(s => s.MemMhz), run.Measured.Count == 0 ? 0 : run.Measured.Average(s => s.MemMhz), run.MemorySlowPct, run.Laps);
                    Console.WriteLine("FPS every 4 s: " + string.Join(" ", run.FpsTrace.Select((x, i) => new { x, i }).GroupBy(x => x.i / 8).Select(g => g.Average(x => x.x).ToString("F0"))));
                    Console.WriteLine("along the run, MHz: " + string.Join(" ", run.Measured.Select((s, i) => new { s, i }).GroupBy(x => x.i / 16).Select(g => g.Average(x => x.s.CoreMhz).ToString("F0"))) + " | W: " + string.Join(" ", run.Measured.Select((s, i) => new { s, i }).GroupBy(x => x.i / 16).Select(g => g.Average(x => x.s.PowerW).ToString("F0"))));
                }
                return 0;
            }
            catch (Exception ex) { Console.WriteLine("ERROR " + ex); return 1; }
        }
    }
}
