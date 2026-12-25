using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace GpuLab
{
    internal enum GameKind { Benchmark, Stress, Compare }

    /// <summary>What was measured with one setting (stock or the lab's): every camera turn on its own, and all sensor readings.</summary>
    internal sealed class GameSide
    {
        public string Name = ""; public readonly List<List<double>> Laps = new List<List<double>>(); public readonly List<Sample> Samples = new List<Sample>();
        public static double FpsOf(List<double> ms) { return ms.Count == 0 ? 0 : ms.Count * 1000 / ms.Sum(); }
        /// <summary>Whole turns weigh the same, whatever their number of frames.</summary>
        public double Fps { get { return Laps.Count == 0 ? 0 : Laps.Average(l => FpsOf(l)); } }
        public double Low1 { get { var all = Laps.SelectMany(l => l).OrderBy(x => x).ToList(); return all.Count < 5 ? 0 : 1000 / all[(int)(all.Count * .99)]; } }
        public double Avg(Func<Sample, double> of) { var l = Samples.Select(of).Where(x => x > 0).ToList(); return l.Count == 0 ? 0 : l.Average(); }
        public int MaxTemp { get { return Samples.Count == 0 ? 0 : Samples.Max(s => s.TempC); } }
        /// <summary>How far this side's turns are apart, in percent of their average: a difference this small means nothing.</summary>
        public double SpreadPct { get { if (Laps.Count < 2) return 0; var f = Laps.Select(l => FpsOf(l)).ToList(); return 100 * (f.Max() - f.Min()) / f.Average(); } }
        /// <summary>Share of the time with the memory below its full speed. Laptops do this at the power limit; the score then swings.</summary>
        public double MemorySlowPct { get { int top = Samples.Count == 0 ? 0 : Samples.Max(s => s.MemMhz); return top == 0 ? 0 : 100.0 * Samples.Count(s => s.MemMhz > 0 && s.MemMhz < top * .97) / Samples.Count; } }
        public string Limits { get { return Samples.Count == 0 ? "-" : Nvml.ReasonText(Samples.GroupBy(s => s.Reasons & ~0x400UL).OrderByDescending(g => g.Count()).First().Key); } }
    }

    /// <summary>
    /// Runs the game scene in its window.
    /// Benchmark: warms up until the temperature stops rising, then scores whole camera turns (one, or three where the memory speed swings).
    /// Stress: the camera circles until Esc; load jumps once per turn, and every few seconds one picture is compared pixel by pixel with the first.
    /// Compare: the same turns with stock and with the lab's setting, in the order A B B A, so warming up hits both sides the same. It ends on
    /// the side it started with, however it ends.
    /// </summary>
    internal sealed class GameRun
    {
        public const double MinWarm = 30, WarmWindow = 25, MaxWarm = 300, MinSettle = 20, SettleWindow = 15, MaxSettle = 120, CheckEvery = 5;

        public GameKind Kind; public bool Full = true; public int W = 2560, H = 1440; public GameQuality Quality = new GameQuality();
        /// <summary>Stress: end by itself after this many seconds (0 = Esc). HoldSeconds: how long the results stay (0 = none, negative = until Esc).</summary>
        public double StressSeconds { get; set; } public double HoldSeconds { get; set; }
        /// <summary>Compare: sets stock (false) or the lab's setting (true) and says what went wrong, null = done. Called off the drawing thread.</summary>
        public Func<bool, string> Switch { get; set; } public bool StartsWithMode { get; set; }
        public readonly GameSide Stock = new GameSide { Name = "Stock" }, Mode = new GameSide { Name = "This setting" };   // benchmark and stress use Mode

        // results
        public string Stopped = "", Renderer = "", RestoreProblem; public double WarmSeconds, SteadyAt = -1, RanSeconds; public int Checks, WrongPixels, BadChecks, Swaps;
        public int Score { get { return (int)Math.Round(Mode.Fps * 100); } }
        public bool Finished { get { return Stopped == ""; } }
        /// <summary>Is anything set on the GPU (curve or memory)? With one: a setting that vanishes during the test means the driver restarted, so it is not stable.</summary>
        public Func<bool> IsSet { get; set; } public bool Dropped { get; private set; }
        private volatile bool _expectSet, _lost;
        private bool Unstable { get { return BadChecks > 0 || Dropped; } }
        private void Keep(GameSide s) { lock (_gate) _keep = s; }   // under the lock: the reader may be adding to the old one

        /// <summary>Another window was in front for a while: it may have used the GPU too.</summary>
        public bool Disturbed { get { return _awayMs > 3000; } }
        private double _awayMs;
        private sealed class Step { public bool Score, Mode; public double Min, Max, Window; public int Laps; }
        private struct Dot { public double T, Temp, Mhz; }
        private readonly object _gate = new object(); private readonly List<Dot> _dots = new List<Dot>(); private double _settleFrom;
        private Sample _now; private string _readError; private volatile bool _over; private volatile bool _stop; private volatile GameSide _keep; private Bitmap _hud;

        /// <summary>Ends the run from outside (the lab closes).</summary>
        public void Stop() { _stop = true; }

        /// <summary>Has the temperature stopped moving? Averages of a fifth of the window, so one flickering degree does not count.</summary>
        internal static bool IsSteady(IList<KeyValuePair<double, double>> temps, double now, double window)
        {
            if (temps.Count == 0 || now - temps[0].Key < window) return false; double lo = double.MaxValue, hi = double.MinValue, w = window / 5;
            for (int i = 0; i < 5; i++) { double a = now - window + i * w; var part = temps.Where(t => t.Key >= a && t.Key < a + w).ToList(); if (part.Count == 0) return false; double m = part.Average(t => t.Value); lo = Math.Min(lo, m); hi = Math.Max(hi, m); }
            return hi - lo <= 1;
        }
        private bool Steady(double now, double window)
        {
            var l = new List<KeyValuePair<double, double>>();                   // from the newest back: asked every frame, and a stress test can run for hours
            lock (_gate) for (int i = _dots.Count - 1; i >= 0 && _dots[i].T >= _settleFrom && _dots[i].T > now - window - 1; i--) l.Add(new KeyValuePair<double, double>(_dots[i].T, _dots[i].Temp));
            l.Reverse(); return IsSteady(l, now, window);
        }

        private List<Step> Plan()
        {
            var warm = new Step { Min = MinWarm, Max = MaxWarm, Window = WarmWindow, Mode = Kind != GameKind.Compare || StartsWithMode };
            if (Kind != GameKind.Compare) return new List<Step> { warm, new Step { Score = true, Laps = 1, Mode = true } };
            bool a = StartsWithMode;
            return new List<Step> { warm, new Step { Score = true, Laps = 1, Mode = a }, new Step { Min = MinSettle, Max = MaxSettle, Window = SettleWindow, Mode = !a }, new Step { Score = true, Laps = 2, Mode = !a }, new Step { Min = MinSettle, Max = MaxSettle, Window = SettleWindow, Mode = a }, new Step { Score = true, Laps = 1, Mode = a } };
        }

        public void Run(Nvml nv)
        {
            var clock = Stopwatch.StartNew(); double pauseAt = nv.PauseAtC(); bool isMode = StartsWithMode; Thread switching = null; string switchError = null;
            var reader = new Thread(() =>                                       // beside the drawing: asking the driver must not cost a frame
            {
                double look = clock.Elapsed.TotalSeconds;
                while (!_over)
                {
                    if (IsSet != null && clock.Elapsed.TotalSeconds - look > 4)      // both sides of a comparison alike
                        try { bool e = _expectSet; if (!IsSet() && e) { Thread.Sleep(300); if (!IsSet() && _expectSet) _lost = true; } look = clock.Elapsed.TotalSeconds; } catch { }
                    try { Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv(); lock (_gate) { _now = s; _dots.Add(new Dot { T = clock.Elapsed.TotalSeconds, Temp = s.TempC, Mhz = s.CoreMhz }); GameSide k = _keep; if (k != null) k.Samples.Add(s); } }
                    catch (Exception ex) { lock (_gate) _readError = ex.Message; }
                    Thread.Sleep(250);
                }
            }) { IsBackground = true };
            GameForm f = null; if (Full) Cursor.Hide();
            try
            {
                KeepAwake.On(); _expectSet = IsSet != null && IsSet(); f = new GameForm(Full); f.Show(); f.Start(W, H, Quality); Renderer = f.Renderer; reader.Start();
                double begin = clock.Elapsed.TotalSeconds, film = begin, last = begin, hud = -1, shown = 0, stepAt = begin, check = begin + 3; int frames = 0, at = 0; List<double> lap = null; double lapAt = 0, paused = 0;
                List<Step> plan = Kind == GameKind.Stress ? null : Plan(); if (Kind == GameKind.Stress) { Keep(Mode); Mode.Laps.Add(lap = new List<double>()); }
                Func<GameSide> side = () => plan == null || plan[at].Mode ? Mode : Stock;
                while (true)
                {
                    Application.DoEvents(); if (f.IsDisposed || _stop) { Stopped = "stopped by you"; break; }
                    double now = clock.Elapsed.TotalSeconds; Sample s; string bad; lock (_gate) { s = _now; bad = _readError; }
                    if (_lost) { Dropped = true; Stopped = "the GPU dropped the setting: its driver restarted"; break; }
                    if (bad != null) { Stopped = "the GPU's sensors cannot be read: " + bad; break; }
                    if (s != null && s.TempC >= pauseAt) { Stopped = "stopped: " + s.TempC + " \u00B0C is too hot"; break; }

                    string doing; double done = -1; bool jump = false;
                    if (plan == null)                                           // stress
                    {
                        if (StressSeconds > 0 && now - begin >= StressSeconds) break; bool held = Steady(now, WarmWindow); if (held && SteadyAt < 0) SteadyAt = now - begin;
                        double turn = (now - begin) % GameScene.Lap; bool jumps = now - begin > 20 && turn > GameScene.Lap - 6; jump = jumps && turn % 1 < .4;   // 0.4 s of nothing, 0.6 s of everything
                        doing = "STRESS TEST  \u00B7  " + Clock(now - begin) + (jumps ? "  \u00B7  load jumps" : held ? "  \u00B7  temperature holds" : "  \u00B7  temperature still settling");
                    }
                    else
                    {
                        Step st = plan[at]; string who = Kind == GameKind.Compare ? side().Name.ToUpperInvariant() : ""; string head = Kind == GameKind.Compare ? "COMPARE  \u00B7  " + who + "  \u00B7  " : "BENCHMARK  \u00B7  ";
                        if (switching != null)
                        {
                            doing = "COMPARE  \u00B7  switching to " + side().Name; if (!switching.IsAlive) { switching = null; _expectSet = isMode; if (switchError != null) { Stopped = "could not switch: " + switchError; break; } stepAt = now; lock (_gate) _settleFrom = now; }
                        }
                        else if (!st.Score)
                        {
                            bool held = Steady(now, st.Window); doing = head + (at == 0 ? "warming up until the temperature holds, " : "letting the temperature settle, ") + Clock(now - stepAt);
                            if (now - stepAt >= st.Min && (held || now - stepAt >= st.Max)) { if (at == 0) { WarmSeconds = now - begin; if (held) SteadyAt = now - begin; } at++; film = last = stepAt = lapAt = now; f.Scene.Cut(); side().Laps.Add(lap = new List<double>()); Keep(side()); }
                        }
                        else
                        {
                            if (now - lapAt >= GameScene.Lap)
                            {
                                lapAt += GameScene.Lap; int n = (int)Math.Round((lapAt - stepAt) / GameScene.Lap); bool swings; lock (_gate) swings = side().MemorySlowPct > 10;
                                if (Kind == GameKind.Benchmark && n == 1 && swings) st.Laps = 3;     // memory speed goes up and down: average it out over more turns
                                if (n < st.Laps) side().Laps.Add(lap = new List<double>());
                                else
                                {
                                    Keep(null); lap = null; at++; if (at >= plan.Count) break; stepAt = now; bool to = plan[at].Mode;
                                    if (to != isMode) { isMode = to; _expectSet = false; switching = new Thread(() => { try { switchError = Switch(to); } catch (Exception ex) { switchError = ex.Message; } }) { IsBackground = true }; switching.Start(); }
                                    continue;
                                }
                            }
                            done = (now - stepAt) / (st.Laps * GameScene.Lap); doing = head + "measuring, " + Math.Ceiling(st.Laps * GameScene.Lap - (now - stepAt)) + " s left";
                        }
                    }

                    // one picture that must always come out the same: in the stress test, and in the parts of a comparison that are not measured
                    if (now >= check && !jump && MayCheck(plan, at, switching))
                    {
                        check = now + CheckEvery; int wrong = f.Scene.CheckPicture(); Swaps = f.Scene.Swaps; if (wrong >= 0) { Checks++; if (wrong > 0) { BadChecks++; WrongPixels += wrong; f.Scene.Alarm = true; } } last = clock.Elapsed.TotalSeconds;
                    }
                    if (now - hud > .5)
                    {
                        if (hud >= 0 && frames > 0) shown = frames / Math.Max(.05, now - hud - paused); frames = 0; paused = 0; hud = now;
                        Hud(f.Scene, doing, done, now - begin, "FPS", shown > 0 ? shown.ToString("0") : "-", "POWER", s == null ? "-" : s.PowerW.ToString("0") + " W", "CLOCK", s == null ? "-" : s.CoreMhz.ToString("0") + " MHz", "VOLTAGE", s == null ? "-" : s.VoltageMv.ToString("0") + " mV", "GPU", s == null ? "-" : s.TempC.ToString("0") + " \u00B0C");
                    }
                    if (jump) { Thread.Sleep(15); double e0 = clock.Elapsed.TotalSeconds; film += e0 - now; paused += e0 - now; last = e0; continue; }    // the film stands still with the GPU
                    f.Frame(now - film); frames++; double end = clock.Elapsed.TotalSeconds; if (Full && !f.InFront) _awayMs += (end - last) * 1000; if (lap != null) lap.Add((end - last) * 1000); last = end;
                }
                Keep(null); _expectSet = false; RanSeconds = clock.Elapsed.TotalSeconds - begin;
                if (switching != null) switching.Join(20000); if (Kind == GameKind.Compare && isMode != StartsWithMode) { isMode = StartsWithMode; RestoreProblem = Switch(StartsWithMode); }
                if (HoldSeconds != 0 && !f.IsDisposed && !_stop) Results(f, clock);
            }
            finally
            {
                _over = true; KeepAwake.Off(); if (Full) Cursor.Show(); if (reader.IsAlive) reader.Join(2000);
                if (switching != null) switching.Join(20000);
                if (Kind == GameKind.Compare && isMode != StartsWithMode) RestoreProblem = Switch(StartsWithMode);      // an error on the way: still end where it began
                if (f != null) f.Close(); if (_hud != null) _hud.Dispose();
            }
        }
        private static bool MayCheck(List<Step> plan, int at, Thread switching) { return plan == null || (switching == null && !plan[at].Score); }
        private static string Clock(double s) { return (int)s / 60 + ":" + ((int)s % 60).ToString("00"); }

        // ---------------- on the picture ----------------

        private static readonly Color Blue = Color.FromArgb(70, 200, 255), Grey = Color.FromArgb(150, 160, 175), Warm = Color.FromArgb(255, 150, 60), Green = Color.FromArgb(70, 220, 120), Red = Color.FromArgb(255, 80, 90);
        private static Font F(float px, bool bold) { return new Font("Segoe UI", px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }
        private static void Text(Graphics g, string t, float px, bool bold, Color c, float x, float y, bool right = false)
        {
            using (Font f = F(px, bold)) using (var b = new SolidBrush(c)) g.DrawString(t, f, b, right ? x - g.MeasureString(t, f).Width : x, y);
        }
        private Graphics Sheet(int w, int h)
        {
            if (_hud != null) _hud.Dispose(); _hud = new Bitmap(w, h, PixelFormat.Format32bppPArgb); Graphics g = Graphics.FromImage(_hud);
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var back = new SolidBrush(Color.FromArgb(190, 8, 10, 14))) g.FillRectangle(back, 0, 0, w, h); using (var b = new SolidBrush(Blue)) g.FillRectangle(b, 0, 0, 5, h); return g;
        }

        /// <summary>The strip of numbers in the corner; in the stress test also the graph of temperature and clock and the picture check.</summary>
        private void Hud(GameScene scene, string title, double done, double ran, params string[] cells)
        {
            bool graph = Kind == GameKind.Stress; int h = graph ? 318 : 170;
            using (Graphics g = Sheet(1040, h))
            {
                Text(g, title, 23, true, Blue, 22, 12); Text(g, "Esc to stop", 20, false, Grey, 1026, 14, true);
                int[] x = { 22, 172, 362, 622, 852 }; for (int i = 0; i < 5; i++) { Text(g, cells[i * 2], 20, false, Grey, x[i] + 3, 56); Text(g, cells[i * 2 + 1], 44, true, Color.White, x[i] - 4, 80); }
                if (done >= 0) using (var a = new SolidBrush(Color.FromArgb(70, 76, 88))) using (var b = new SolidBrush(Blue)) { g.FillRectangle(a, 22, 154, 996, 4); g.FillRectangle(b, 22, 154, (float)(996 * Math.Min(1, done)), 4); }
                if (graph)
                {
                    Graph(g, new Rectangle(26, 178, 988, 90), d => d.Temp, Warm, "\u00B0C"); Graph(g, new Rectangle(26, 178, 988, 90), d => d.Mhz, Blue, "MHz");
                    Text(g, CheckText(), 20, true, BadChecks > 0 ? Red : Checks > 0 ? Green : Grey, 22, 280);
                }
            }
            scene.SetHud(_hud, false);
        }
        private string CheckText()
        {
            return Checks == 0 ? _over || RanSeconds > 0 ? "Stopped before the first picture check" : "Picture check starts in a moment" : BadChecks > 0 ? "UNSTABLE: " + BadChecks + " of " + Checks + " picture checks had wrong pixels" : "Picture check: " + Checks + " passed, no wrong pixel";
        }
        private void Graph(Graphics g, Rectangle r, Func<Dot, double> of, Color c, string unit)
        {
            List<Dot> d; lock (_gate) d = _dots.Where(q => of(q) > 0).ToList(); if (d.Count < 8) return; int per = Math.Max(1, d.Count / 240);
            var v = d.Select((q, i) => new { q, i }).GroupBy(q => q.i / per).Select(q => new { T = q.Average(z => z.q.T), V = q.Average(z => of(z.q)) }).ToList(); if (v.Count < 2) return;
            double lo = v.Min(q => q.V), hi = v.Max(q => q.V), t0 = v[0].T, t1 = v[v.Count - 1].T, pad = unit == "MHz" ? 60 : 4; if (hi - lo < pad) { double m = (hi + lo) / 2; lo = m - pad / 2; hi = m + pad / 2; }
            using (var p = new Pen(c, 2.5f) { LineJoin = LineJoin.Round }) g.DrawLines(p, v.Select(q => new PointF((float)(r.X + 92 + (r.Width - 184) * (q.T - t0) / (t1 - t0)), (float)(r.Bottom - 4 - (r.Height - 8) * (q.V - lo) / (hi - lo)))).ToArray());
            bool right = unit == "MHz"; float x = right ? r.Right : r.X; Text(g, hi.ToString("0") + " " + unit, 18, false, c, x, r.Y - 6, right); Text(g, lo.ToString("0") + " " + unit, 18, false, c, x, r.Bottom - 20, right);
        }

        /// <summary>The numbers at the end, over the last picture. The GPU rests meanwhile.</summary>
        private void Results(GameForm f, Stopwatch clock)
        {
            f.Scene.SetHud(DrawResults(), true); double from = clock.Elapsed.TotalSeconds;
            while (!f.IsDisposed && !_stop && (HoldSeconds < 0 || clock.Elapsed.TotalSeconds - from < HoldSeconds)) { Application.DoEvents(); if (f.IsDisposed) break; f.ShowLast(); Thread.Sleep(40); }
        }
        internal Bitmap DrawResults()
        {
            using (Graphics g = Sheet(1240, Kind == GameKind.Compare && Finished ? 700 : 560))
            {
                Text(g, Kind == GameKind.Compare ? "STOCK AGAINST " + Mode.Name.ToUpperInvariant() : Kind == GameKind.Stress ? "STRESS TEST" : "BENCHMARK", 30, true, Blue, 40, 28); Text(g, "Esc to close", 22, false, Grey, 1200, 34, true); if (Disturbed) Text(g, "Another window was in front during the test: it may have used the GPU, so don't trust these numbers.", 22, true, Warm, 42, 66);
                if (Kind == GameKind.Compare && Finished)
                {
                    float y = 96; Text(g, "Stock", 26, true, Grey, 640, y, true); Text(g, "Setting", 26, true, Color.White, 890, y, true); Text(g, "Difference", 26, true, Grey, 1200, y, true); y += 50;
                    foreach (string[] r in Rows()) { Text(g, r[0], 28, false, Grey, 40, y); Text(g, r[1], 32, false, Color.White, 640, y - 3, true); Text(g, r[2], 32, true, Color.White, 890, y - 3, true); Text(g, r[3], 32, true, r[4] == "+" ? Green : r[4] == "-" ? Red : Grey, 1200, y - 3, true); y += 54; }
                    y += 14; Text(g, Verdict(), 28, true, Color.White, 40, y); Text(g, string.Format("Repeats of the same setting were up to {0:0.0} % apart: smaller differences mean nothing.", Noise), 22, false, Grey, 42, y + 44);
                    Text(g, RestoreProblem != null ? "Could not put your setting back: " + RestoreProblem : "Your GPU is back on " + (StartsWithMode ? Mode.Name : "stock") + ".", 22, false, RestoreProblem != null ? Red : Grey, 42, y + 76);
                    if (Math.Max(Stock.MemorySlowPct, Mode.MemorySlowPct) > 5) Text(g, string.Format("Power limit: the memory ran slower {0:0} % of the time at stock, {1:0} % with the setting. Results then vary per run.", Stock.MemorySlowPct, Mode.MemorySlowPct), 22, false, Warm, 42, y + 108);
                }
                else
                {
                    if (Kind == GameKind.Benchmark && Finished) { Text(g, Score.ToString(), 110, true, Color.White, 30, 76); Text(g, "points", 30, false, Grey, 44, 216); }
                    else { bool good = Kind == GameKind.Stress && Checks > 0; Text(g, Unstable ? "Unstable" : Finished || Stopped == "stopped by you" ? good ? "No errors" : "No result" : "Stopped", 80, true, Unstable ? Red : good ? Green : Color.White, 32, 84); Text(g, Kind == GameKind.Stress && (Finished || BadChecks > 0 || Stopped == "stopped by you") ? CheckText() + ", " + Clock(RanSeconds) + " long" : Stopped, 26, false, Grey, 42, 200); }
                    string[] n = { "Average FPS", "Slowest 1 %", "Clock", "Voltage", "Power", "Hottest" }, v = { Mode.Fps.ToString("0.0"), Mode.Low1.ToString("0.0"), Mode.Avg(s => s.CoreMhz).ToString("0") + " MHz", Mode.Avg(s => s.VoltageMv).ToString("0") + " mV", Mode.Avg(s => s.PowerW).ToString("0") + " W", Mode.MaxTemp + " \u00B0C" };
                    for (int i = 0; i < 6; i++) { float x = 42 + i % 3 * 390, y = 280 + i / 3 * 110; Text(g, n[i], 24, false, Grey, x, y); Text(g, v[i], 44, true, Color.White, x - 3, y + 28); }
                    Text(g, "Held back by: " + Mode.Limits + (SteadyAt >= 0 ? "   \u00B7   temperature steady after " + Clock(SteadyAt) : ""), 24, false, Grey, 42, 505);
                }
            }
            return _hud;
        }

        public double Noise { get { return Math.Max(Stock.SpreadPct, Mode.SpreadPct); } }
        public double GainPct { get { return Stock.Fps <= 0 ? 0 : 100 * (Mode.Fps / Stock.Fps - 1); } }
        /// <summary>"6 % faster with 18 W less", or that there is no difference worth the name.</summary>
        public string Verdict()
        {
            double w = Mode.Avg(s => s.PowerW) - Stock.Avg(s => s.PowerW), c = Mode.Avg(s => s.TempC) - Stock.Avg(s => s.TempC); bool same = Math.Abs(GainPct) <= Math.Max(1, Noise);
            return BadChecks > 0 ? "Unstable: the picture had wrong pixels" : (same ? "Same speed" : Math.Abs(GainPct).ToString("0.0") + " % " + (GainPct > 0 ? "faster" : "slower")) + (Math.Abs(w) < 2 ? ", same power" : ", " + Math.Abs(w).ToString("0") + " W " + (w < 0 ? "less" : "more")) + (Math.Abs(c) < 1.5 ? "" : ", " + Math.Abs(c).ToString("0") + " \u00B0C " + (c < 0 ? "cooler" : "hotter"));
        }
        /// <summary>Name, stock, setting, difference, and + (better), - (worse) or nothing.</summary>
        public List<string[]> Rows()
        {
            var rows = new List<string[]>(); double small = Math.Max(1, Noise);
            Action<string, double, double, string, string, int, double> add = (n, a, b, fmt, unit, good, tiny) => { double p = a <= 0 ? 0 : 100 * (b / a - 1); rows.Add(new[] { n, a.ToString(fmt) + unit, b.ToString(fmt) + unit, p.ToString("+0.0;-0.0;0.0") + " %", good == 0 || Math.Abs(p) <= tiny ? "" : p * good > 0 ? "+" : "-" }); };
            add("Average FPS", Stock.Fps, Mode.Fps, "0.0", "", 1, small); add("Slowest 1 %", Stock.Low1, Mode.Low1, "0.0", "", 1, Math.Max(5, small)); add("Clock", Stock.Avg(s => s.CoreMhz), Mode.Avg(s => s.CoreMhz), "0", " MHz", 0, 0);
            add("Voltage", Stock.Avg(s => s.VoltageMv), Mode.Avg(s => s.VoltageMv), "0", " mV", 0, 0); double pa = Stock.Avg(s => s.PowerW), pb = Mode.Avg(s => s.PowerW); add("Power", pa, pb, "0", " W", -1, 1.5);
            add("FPS per 100 W", pa <= 0 ? 0 : 100 * Stock.Fps / pa, pb <= 0 ? 0 : 100 * Mode.Fps / pb, "0.0", "", 1, small);
            double ta = Stock.Avg(s => s.TempC), tb = Mode.Avg(s => s.TempC); rows.Add(new[] { "Temperature", ta.ToString("0") + " \u00B0C", tb.ToString("0") + " \u00B0C", (tb - ta).ToString("+0;-0;0") + " \u00B0C", Math.Abs(tb - ta) < 1.5 ? "" : tb < ta ? "+" : "-" }); return rows;
        }
    }

    /// <summary>
    /// The comparison's two sides on the GPU: stock (curve and memory) or one lab setting. Keeps the saved curve as it was: while the setting is
    /// on trial its crash marker is in gpu-curve.txt (a PC that freezes then does not bring it back at the next start), afterwards the old file is back.
    /// </summary>
    internal sealed class CurveSwitch
    {
        private readonly object _gate = new object(); private bool _ended;
        private readonly SavedCurve _mode, _before; private readonly List<ScanPoint> _plan; private readonly int _mem;
        /// <param name="mode">the setting; its MemMhz is the memory offset that belongs to it</param>
        public CurveSwitch(SavedCurve mode, List<ScanPoint> plan) { _mode = mode; _plan = plan; _mem = mode.MemMhz; _before = CurveStore.Load(); _before.Pending = false; }

        public string To(bool mode)
        {
            lock (_gate) return _ended ? null : Set(mode);
        }
        private string Set(bool mode)
        {
            string problem;
            if (!mode)
            {
                bool ok = NvCurve.ResetToStock(); problem = ok ? null : NvCurve.LastError; if (_mem != 0 && !NvCurve.SetMemOffset(0)) problem = problem ?? "memory clock: " + NvCurve.LastError;
                CurveStore.Save(_before); LabMark.Note(); return problem;
            }
            GuardSignal.Hold(); SavedCurve c = _mode.WithFlat(_mode.Mv, _mode.Mhz, _mode.Margin, _mode.Lowered); c.MemMhz = _mem; c.Auto = _before.Auto; c.Pending = true;
            if (!CurveStore.Save(c)) return "gpu-curve.txt could not be written (the crash guard needs it)";
            if (!CurveApply.Write(c, _plan, out problem)) { NvCurve.ResetToStock(); CurveStore.Save(_before); LabMark.Note(); return problem; }
            if (_mem != 0 && !NvCurve.SetMemOffset(_mem)) return "memory clock: " + NvCurve.LastError;
            LabMark.Note(); return null;
        }
        /// <summary>The run is over: the file says what it said before.</summary>
        public void Finish() { lock (_gate) { if (!_ended) { _ended = true; CurveStore.Save(_before); } } GuardSignal.Release(); }
        /// <summary>Windows is closing (or the user signs out) in the middle: that side back on at once, the file as it was, nothing more after it.</summary>
        public void EndNow(bool mode) { lock (_gate) if (!_ended) { Set(mode); _ended = true; CurveStore.Save(_before); } GuardSignal.Release(); }
    }
}
