using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// Runs the game scene in its window. Benchmark: warms up until the temperature stops rising, then scores whole turns of the camera (one, or three where the memory speed swings),
    /// so every PC draws the same film. Stress: the camera keeps circling until Esc or the time is up. Changes nothing on the GPU.
    /// </summary>
    internal sealed class GameRun
    {
        [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);

        /// <summary>Warm enough: at least MinWarm seconds, and the averaged temperature moved no more than 1 degree in the last Window seconds. MaxWarm ends the wait.</summary>
        public const double MinWarm = 30, Window = 25, MaxWarm = 300;
        public bool Benchmark { get; set; } public double StressSeconds { get; set; } public bool Full = true; public int W = 2560, H = 1440; public GameQuality Quality = new GameQuality();

        // results
        public string Stopped = "", Renderer = ""; public double Fps, Low1, WarmSeconds, SteadyAt = -1, RanSeconds; public int Laps = 1; public bool Steady;
        public readonly List<Sample> Measured = new List<Sample>();
        /// <summary>Frames per second every half second, from the start.</summary>
        public readonly List<double> FpsTrace = new List<double>();
        public int Score { get { return (int)Math.Round(Fps * 100); } }
        /// <summary>Share of the measured time with the memory below its full speed, in percent. Laptops do this at the power limit; the score then swings.</summary>
        public double MemorySlowPct { get { int top = Measured.Count == 0 ? 0 : Measured.Max(s => s.MemMhz); return top == 0 ? 0 : 100.0 * Measured.Count(s => s.MemMhz > 0 && s.MemMhz < top * .97) / Measured.Count; } }
        public bool Finished { get { return Stopped == ""; } }
        public double Median(Func<Sample, double> of) { var l = Measured.Select(of).OrderBy(x => x).ToList(); return l.Count == 0 ? 0 : l[l.Count / 2]; }

        private readonly object _gate = new object(); private readonly List<KeyValuePair<double, double>> _temps = new List<KeyValuePair<double, double>>();
        private Sample _now; private string _readError; private volatile bool _over, _keep; private Bitmap _hud;

        /// <summary>Has the temperature stopped rising? Averages of 5 s, so one flickering degree does not count.</summary>
        internal static bool IsSteady(IList<KeyValuePair<double, double>> temps, double now)
        {
            if (temps.Count == 0 || now - temps[0].Key < Window) return false; double lo = double.MaxValue, hi = double.MinValue;
            for (int i = 0; i < 5; i++) { double a = now - Window + i * 5; var part = temps.Where(t => t.Key >= a && t.Key < a + 5).ToList(); if (part.Count == 0) return false; double m = part.Average(t => t.Value); lo = Math.Min(lo, m); hi = Math.Max(hi, m); }
            return hi - lo <= 1;
        }

        public void Run(Nvml nv)
        {
            var clock = Stopwatch.StartNew(); double pauseAt = nv.PauseAtC();
            var reader = new Thread(() =>                                       // beside the drawing: asking the driver must not cost a frame
            {
                while (!_over)
                {
                    try { Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv(); lock (_gate) { _now = s; double t = clock.Elapsed.TotalSeconds; _temps.Add(new KeyValuePair<double, double>(t, s.TempC)); _temps.RemoveAll(x => x.Key < t - Window - 1); if (_keep) Measured.Add(s); } }
                    catch (Exception ex) { lock (_gate) _readError = ex.Message; }
                    Thread.Sleep(250);
                }
            }) { IsBackground = true };
            var f = new GameForm(Full); if (Full) Cursor.Hide();
            try
            {
                SetThreadExecutionState(0x80000003); f.Show(); f.Start(W, H, Quality); Renderer = f.Renderer; reader.Start();
                double begin = clock.Elapsed.TotalSeconds, film = begin, last = begin, hud = -1, shown = 0; int frames = 0; bool scoring = false; var ms = new List<double>();
                while (true)
                {
                    Application.DoEvents(); if (f.IsDisposed) { Stopped = "stopped by you"; break; }
                    double now = clock.Elapsed.TotalSeconds; Sample s; string bad; bool steady; lock (_gate) { s = _now; bad = _readError; steady = IsSteady(_temps, now); }
                    if (bad != null) { Stopped = "the GPU's sensors cannot be read: " + bad; break; }
                    if (s != null && s.TempC >= pauseAt) { Stopped = "stopped: " + s.TempC + " \u00B0C is too hot"; break; }
                    if (steady && SteadyAt < 0) SteadyAt = now - begin;
                    if (Benchmark && !scoring && now - begin >= MinWarm && (steady || now - begin >= MaxWarm)) { scoring = true; Steady = steady; WarmSeconds = now - begin; film = last = now; f.Scene.Cut(); lock (_gate) Measured.Clear(); _keep = true; }
                    if (Benchmark && scoring && now - film >= Laps * GameScene.Lap)
                    {
                        bool swings; lock (_gate) swings = MemorySlowPct > 10; if (Laps > 1 || !swings) break; Laps = 3;     // memory speed goes up and down: average it out over more turns
                    }
                    if (!Benchmark) { _keep = true; Steady = steady; if (StressSeconds > 0 && now - begin >= StressSeconds) break; }
                    if (now - hud > .5)
                    {
                        if (hud >= 0) { shown = frames / (now - hud); FpsTrace.Add(shown); } frames = 0; hud = now; double left = scoring ? Laps * GameScene.Lap - (now - film) : 0;
                        string title = Benchmark ? scoring ? "BENCHMARK  \u00B7  measuring, " + Math.Ceiling(left) + " s left" : "BENCHMARK  \u00B7  warming up until the temperature holds, " + Clock(now - begin) : "STRESS TEST  \u00B7  " + Clock(now - begin) + (steady ? "  \u00B7  temperature holds" : "  \u00B7  temperature still settling");
                        Hud(f.Scene, title, scoring ? (now - film) / (Laps * GameScene.Lap) : -1, "FPS", shown > 0 ? shown.ToString("0") : "-", "POWER", s == null ? "-" : s.PowerW.ToString("0") + " W", "CLOCK", s == null ? "-" : s.CoreMhz.ToString("0") + " MHz", "VOLTAGE", s == null ? "-" : s.VoltageMv.ToString("0") + " mV", "GPU", s == null ? "-" : s.TempC.ToString("0") + " \u00B0C");
                    }
                    f.Frame(now - film); frames++; double end = clock.Elapsed.TotalSeconds; if (scoring || !Benchmark) ms.Add((end - last) * 1000); last = end;
                }
                _keep = false; RanSeconds = clock.Elapsed.TotalSeconds - begin;
                if (ms.Count > 5) { Fps = ms.Count * 1000 / ms.Sum(); ms.Sort(); Low1 = 1000 / ms[(int)(ms.Count * .99)]; }
            }
            finally { _over = true; SetThreadExecutionState(0x80000000); if (Full) Cursor.Show(); if (reader.IsAlive) reader.Join(2000); f.Close(); if (_hud != null) _hud.Dispose(); }
        }
        private static string Clock(double s) { return (int)s / 60 + ":" + ((int)s % 60).ToString("00"); }

        /// <summary>The strip of numbers in the corner of the picture.</summary>
        private void Hud(GameScene scene, string title, double done, params string[] cells)
        {
            if (_hud != null) _hud.Dispose(); _hud = new Bitmap(1040, 170, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(_hud)) using (var back = new SolidBrush(Color.FromArgb(175, 8, 10, 14))) using (var blue = new SolidBrush(Color.FromArgb(70, 200, 255))) using (var grey = new SolidBrush(Color.FromArgb(150, 160, 175))) using (var white = new SolidBrush(Color.White))
            using (var small = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel)) using (var head = new Font("Segoe UI", 23, FontStyle.Bold, GraphicsUnit.Pixel)) using (var big = new Font("Segoe UI", 44, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; g.FillRectangle(back, 0, 0, 1040, 170); g.FillRectangle(blue, 0, 0, 5, 170); g.DrawString(title, head, blue, 22, 12); g.DrawString("Esc to stop", small, grey, 920, 14);
                int[] x = { 22, 172, 362, 622, 852 }; for (int i = 0; i < 5; i++) { g.DrawString(cells[i * 2], small, grey, x[i] + 3, 56); g.DrawString(cells[i * 2 + 1], big, white, x[i] - 4, 80); }
                if (done >= 0) { g.FillRectangle(grey, 22, 154, 996, 4); g.FillRectangle(blue, 22, 154, (float)(996 * Math.Min(1, done)), 4); }
            }
            scene.SetHud(_hud);
        }
    }
}
