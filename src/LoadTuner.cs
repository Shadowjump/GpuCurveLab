using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GpuLab
{
    /// <summary>
    /// What the furry donut computes per pixel: texture reads and math rounds. Which mix draws the most power differs per
    /// GPU and is touchy (RTX 5080: 2/32 = 440 W, 2/64 = 402 W), so it is measured once per card and kept in load-mix.txt.
    /// </summary>
    internal sealed class LoadMix
    {
        public int Tex, Math;
        public double Watts;

        public static LoadMix Default { get { return new LoadMix { Tex = 2, Math = 32 }; } }
        private static string FilePath { get { return Path.Combine(LabPaths.Dir, "load-mix.txt"); } }

        /// <summary>This GPU's measured mix, or null if it was never measured.</summary>
        public static LoadMix Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                string[] f = File.ReadAllText(FilePath).Trim().Split(' ');
                var m = new LoadMix { Tex = int.Parse(f[0], CultureInfo.InvariantCulture), Math = int.Parse(f[1], CultureInfo.InvariantCulture), Watts = double.Parse(f[2], CultureInfo.InvariantCulture) };
                return m.Tex >= 0 && m.Tex <= 8 && m.Math >= 1 && m.Math <= 128 ? m : null;
            }
            catch { return null; }
        }

        public void Save()
        {
            try { LabPaths.WriteAtomic(FilePath, string.Format(CultureInfo.InvariantCulture, "{0} {1} {2:F1}\r\n", Tex, Math, Watts)); }
            catch { }
        }
    }

    /// <summary>
    /// Finds the heaviest mix: warms the GPU up, runs each mix for a few seconds and keeps the one that drew the most
    /// power. Mixes within 1% (a GPU at its power limit) are decided by the lowest clock: same watts, heavier work.
    /// Driven by the caller's sensor ticks; the load must run at full intensity.
    /// </summary>
    internal sealed class LoadTuner
    {
        private const double WarmSeconds = 10, MixSeconds = 7, SettleSeconds = 3;   // the driver's power reading is a ~1 s average
        private static readonly int[,] Mixes = { { 2, 32 }, { 2, 24 }, { 2, 16 }, { 2, 48 }, { 1, 16 }, { 1, 32 }, { 3, 32 }, { 3, 48 } };
        public static int Seconds { get { return (int)(WarmSeconds + MixSeconds * Mixes.GetLength(0)); } }

        private sealed class Result { public LoadMix Mix; public double Mhz; }

        private readonly GlLoad _load;
        private readonly int _pauseC;
        private readonly List<Result> _done = new List<Result>();
        private int _i = -1, _n;
        private double _w, _mhz;
        private DateTime _since = Mono.Now;

        public string Log = "";
        public int Index { get { return Math.Max(0, _i) + 1; } }
        public int Count { get { return Mixes.GetLength(0); } }

        public LoadTuner(GlLoad load, int pauseC) { _load = load; _pauseC = pauseC; _load.SetMix(LoadMix.Default); }

        /// <summary>One sensor reading. True = finished; Best is then the winner.</summary>
        public bool Step(Sample s)
        {
            if (s.TempC >= _pauseC) { Log += "too hot, stopped early. "; return true; }   // no unfair comparison under throttling
            double t = (Mono.Now - _since).TotalSeconds;
            if (_i < 0) { if (t >= WarmSeconds) Next(); return false; }
            if (t >= SettleSeconds && t < MixSeconds && s.PowerW > 0 && s.CoreMhz > 0) { _w += s.PowerW; _mhz += s.CoreMhz; _n++; }
            if (t < MixSeconds) return false;
            if (_n > 0)
            {
                _done.Add(new Result { Mix = new LoadMix { Tex = Mixes[_i, 0], Math = Mixes[_i, 1], Watts = _w / _n }, Mhz = _mhz / _n });
                Log += string.Format(CultureInfo.InvariantCulture, "{0}/{1}: {2:F0} W {3:F0} MHz. ", Mixes[_i, 0], Mixes[_i, 1], _w / _n, _mhz / _n);
            }
            return !Next();
        }

        private bool Next()
        {
            _i++; _w = _mhz = 0; _n = 0; _since = Mono.Now;
            if (_i >= Count) { _i = Count - 1; return false; }
            _load.SetMix(new LoadMix { Tex = Mixes[_i, 0], Math = Mixes[_i, 1] });
            return true;
        }

        /// <summary>The heaviest mix measured, or null if power could not be read or it stopped before the first one.</summary>
        public LoadMix Best
        {
            get
            {
                double top = 0; foreach (Result r in _done) top = Math.Max(top, r.Mix.Watts);
                Result best = null;
                foreach (Result r in _done)
                    if (r.Mix.Watts >= top * 0.99 && (best == null || r.Mhz < best.Mhz - 5 || (r.Mhz < best.Mhz + 5 && r.Mix.Watts > best.Mix.Watts))) best = r;
                return best == null ? null : best.Mix;
            }
        }
    }
}
