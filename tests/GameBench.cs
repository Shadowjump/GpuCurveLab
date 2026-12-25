using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>The game scene on its own, measured: FPS, watts, clock, voltage, limits. Changes nothing on the GPU.
    /// --seconds N --warm N --res WxH --window --shot file --at T (the film's second for the picture) --q tex,ao,shadow,fog,rays,steps,shadow size</summary>
    internal static class GameBench
    {
        [STAThread]
        private static int Main(string[] a)
        {
            Func<string, string, string> arg = (n, d) => { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; };
            double secs = double.Parse(arg("--seconds", "20")), warm = double.Parse(arg("--warm", "6")); string[] r = arg("--res", "2560x1440").Split('x'); string shot = arg("--shot", null); var q = new GameQuality();
            string qs = arg("--q", null); if (qs != null) { int[] v = qs.Split(',').Select(int.Parse).ToArray(); q.TexLayers = v[0]; q.AoSamples = v[1]; q.ShadowTaps = v[2]; q.FogSteps = v[3]; q.SsrRays = v[4]; q.SsrSteps = v[5]; if (v.Length > 6) q.ShadowSize = v[6]; }
            var load = Stopwatch.StartNew(); var f = new GameForm(Array.IndexOf(a, "--window") < 0);
            try
            {
                f.Show(); f.Start(int.Parse(r[0]), int.Parse(r[1]), q); Console.WriteLine("{0} | {1:N0} triangles | ready in {2:F1} s", f.Renderer, f.Scene.Triangles, load.Elapsed.TotalSeconds);
                if (shot != null) { double t0 = double.Parse(arg("--at", "4")); for (int i = 0; i < 40; i++) f.Frame(t0 + i / 60.0); f.Scene.Save(shot); Console.WriteLine("gl error 0x{0:X}", Gl.glGetError()); }
                if (secs <= 0) return 0;
                using (var nv = new Nvml())
                {
                    var got = new List<Sample>(); var ms = new List<double>(); var clock = Stopwatch.StartNew(); double last = 0, look = 0;
                    while (!f.IsDisposed && clock.Elapsed.TotalSeconds < warm + secs)
                    {
                        Application.DoEvents(); if (f.IsDisposed) break; f.Frame(clock.Elapsed.TotalSeconds); double now = clock.Elapsed.TotalSeconds;
                        if (now > warm) { ms.Add((now - last) * 1000); if (now - look > .25) { look = now; Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv(); got.Add(s); if (s.TempC >= nv.PauseAtC()) { Console.WriteLine("stopped: too hot"); break; } } }
                        last = now;
                    }
                    if (ms.Count < 5 || got.Count < 5) { Console.WriteLine("RESULT too short"); return 1; }
                    ms.Sort(); Func<Func<Sample, double>, double> med = g => { var l = got.Select(g).OrderBy(x => x).ToList(); return l[l.Count / 2]; };
                    Console.WriteLine("RESULT {0:F1} FPS, slowest 1% {1:F1} | {2:F0} W | {3:F0} MHz @ {4:F0} mV | load {5:F0}% | {6:F0} C | held back by: {7} | {8} q {9},{10},{11},{12},{13},{14}", ms.Count / (ms.Sum() / 1000), 1000 / ms[(int)(ms.Count * .99)], med(s => s.PowerW), med(s => s.CoreMhz), med(s => s.VoltageMv), med(s => s.LoadPct), got.Max(s => s.TempC),
                        Nvml.ReasonText(got.GroupBy(s => s.Reasons & ~0x400UL).OrderByDescending(g => g.Count()).First().Key), arg("--res", "2560x1440"), q.TexLayers, q.AoSamples, q.ShadowTaps, q.FogSteps, q.SsrRays, q.SsrSteps);
                }
                return 0;
            }
            catch (Exception ex) { Console.WriteLine("ERROR " + ex); return 1; }
            finally { f.Close(); }
        }
    }
}
