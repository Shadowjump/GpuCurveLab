using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;

namespace GpuLab
{
    /// <summary>The game scene on its own. No arguments = benchmark. Only --compare changes the GPU.
    /// --stress [--seconds N] | --compare mv,mhz --data copy | --hold N (results stay N s) | --sheet file (12 pictures of the camera's turn) | --shot file --at T | --window --res WxH --q tex,ao,shadow,fog,rays,steps,shadow size,bounce rays,bounce steps</summary>
    internal static class GameBench
    {
        [STAThread]
        private static int Main(string[] a)
        {
            Func<string, string, string> arg = (n, d) => { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; };
            string panel = arg("--panel", null);                             // the results screens with made-up numbers, no GPU work: three pictures
            if (panel != null)
            {
                foreach (GameKind k in new[] { GameKind.Compare, GameKind.Benchmark, GameKind.Stress })
                {
                    var g = new GameRun { Kind = k, StartsWithMode = true, Checks = 24, SteadyAt = 77, RanSeconds = 125 }; g.Mode.Name = "Best efficiency";
                    for (int i = 0; i < 2; i++) foreach (GameSide s in new[] { g.Stock, g.Mode }) { bool m = s == g.Mode; s.Laps.Add(Enumerable.Range(0, 900).Select(z => (m ? 38.5 : 41.2) + z % 7 + i * .3).ToList()); s.Samples.Add(new Sample { CoreMhz = m ? 2549 : 2459, VoltageMv = m ? 866 : 908, PowerW = m ? 126 : 139, TempC = m ? 74 : 78, MemMhz = 14001, Reasons = 4 }); if (!m && k == GameKind.Compare) s.Samples.Add(new Sample { CoreMhz = 2459, VoltageMv = 908, PowerW = 139, TempC = 78, MemMhz = 11001, Reasons = 4 }); }
                    g.DrawResults().Save(panel + k + ".png", ImageFormat.Png);
                }
                return 0;
            }
            string[] r = arg("--res", "2560x1440").Split('x'); var q = new GameQuality(); int w = int.Parse(r[0]), h = int.Parse(r[1]); string qs = arg("--q", null), sheet = arg("--sheet", null), shot = arg("--shot", null);
            if (qs != null) { int[] v = qs.Split(',').Select(int.Parse).ToArray(); q.TexLayers = v[0]; q.AoSamples = v[1]; q.ShadowTaps = v[2]; q.FogSteps = v[3]; q.SsrRays = v[4]; q.SsrSteps = v[5]; if (v.Length > 6) q.ShadowSize = v[6]; if (v.Length > 8) { q.GiRays = v[7]; q.GiSteps = v[8]; } }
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
                    string cmp = arg("--compare", null), hold = arg("--hold", "0");
                    var run = new GameRun { Kind = cmp != null ? GameKind.Compare : Array.IndexOf(a, "--stress") >= 0 ? GameKind.Stress : GameKind.Benchmark, StressSeconds = double.Parse(arg("--seconds", "0")), HoldSeconds = double.Parse(hold), Full = Array.IndexOf(a, "--window") < 0, W = w, H = h, Quality = q };
                    CurveSwitch sw = null; System.Threading.Timer stop = null;
                    if (cmp != null)
                    {
                        // CHANGES THE GPU'S CURVE for the run and puts stock back. --compare mv,mhz --data folder: a COPY of the lab's data folder's parent, never the real one
                        string root = arg("--data", null); if (root == null || !System.IO.Directory.Exists(System.IO.Path.Combine(root, "GpuCurveLab"))) throw new ArgumentException("--data: the copy's parent folder is missing"); LabPaths.Root = root;
                        List<CurvePoint> now = NvCurve.Read(); if (now == null || now.Any(p => p.OffsetMhz != 0)) throw new InvalidOperationException("the curve must be stock before this test");
                        int[] v = cmp.Split(',').Select(int.Parse).ToArray(); sw = new CurveSwitch(new SavedCurve { Mv = v[0], Mhz = v[1] }, null); run.Switch = sw.To; run.Mode.Name = v[1] + " @ " + v[0];
                    }
                    if (Array.IndexOf(a, "--stopswitched") >= 0) stop = new System.Threading.Timer(delegate { if (run.Mode.Laps.Count > 0) run.Stop(); }, null, 1000, 1000);   // ends it in the middle of the other side: it must still put the first one back
                    try { run.Run(nv); } finally { if (stop != null) stop.Dispose(); if (sw != null) { sw.Finish(); List<CurvePoint> back = NvCurve.Read(); Console.WriteLine("curve at the end: " + (back != null && back.All(p => p.OffsetMhz == 0) ? "stock" : "NOT STOCK")); } }
                    Console.WriteLine("RESULT {0} {1} {2} | ran {3:F0} s, warm-up {4:F0} s, steady at {5:F0} s | picture checks {6}, bad {7}, wrong pixels {8}, shader swaps {9}", run.Kind, run.Kind == GameKind.Benchmark && run.Finished ? run.Score.ToString() : "", run.Stopped, run.RanSeconds, run.WarmSeconds, run.SteadyAt, run.Checks, run.BadChecks, run.WrongPixels, run.Swaps);
                    foreach (GameSide s in new[] { run.Stock, run.Mode }) if (s.Laps.Count > 0) Console.WriteLine("  {0}: {1:F1} FPS (turns {2}), slowest 1% {3:F1} | {4:F0} W | {5:F0} MHz @ {6:F0} mV | {7} C | {8} | memory slowed {9:F0}%", s.Name, s.Fps, string.Join(" ", s.Laps.Select(l => GameSide.FpsOf(l).ToString("F1"))), s.Low1, s.Avg(x => x.PowerW), s.Avg(x => x.CoreMhz), s.Avg(x => x.VoltageMv), s.MaxTemp, s.Limits, s.MemorySlowPct);
                    if (run.Kind == GameKind.Compare && run.Finished) { foreach (string[] l in run.Rows()) Console.WriteLine("  " + string.Join(" | ", l)); Console.WriteLine("  " + run.Verdict() + string.Format(" (noise {0:F1} %)", run.Noise)); }
                }
                return 0;
            }
            catch (Exception ex) { Console.WriteLine("ERROR " + ex); return 1; }
        }
    }
}
