using System;

namespace GpuLab
{
    /// <summary>
    /// How much of the heavy 3D load a test step runs. A voltage is only proven at a clock if it holds there under the
    /// heaviest load the GPU can meet AT that point: a heavier one lowers the clock (power limit, heat), and the GPU is then
    /// at another point of the curve. So during a step the heavy share climbs while the clock under test holds and the power
    /// stays under the limit, and backs off when the clock slips or the GPU nears its pause temperature.
    /// Measured on a 5070 Ti laptop at 2000 MHz / ~790 mV: the scan load up to 0.3.11 on laptops (CUDA check + the light flat
    /// load) drew 68 W, donut + check 115 W, the donut alone 132 W. So laptops were proven at about half the current a heavy
    /// game can draw at the same voltage (an RTX 3070 Ti laptop: 92 of 140 W at 762 mV, and that pick crashed in games).
    /// </summary>
    internal sealed class LoadFill
    {
        public const double Up = 0.1, Down = 0.15;
        /// <summary>The clock has slipped when it is more than this under the best clock of the step. Judged against the
        /// step's own best: some GPUs always run 15-40 MHz under the clock asked for. A heavier load alone costs one bin.</summary>
        public const int SlipMhz = 25;
        /// <summary>Power counts as at the limit from this share of it.</summary>
        public const double FullShare = 0.96;
        /// <summary>This close to the scan's pause temperature: no more climbing / back off.</summary>
        public const int WarmMarginC = 4, HotMarginC = 2;
        /// <summary>The check's share at the heaviest load (one ~25 ms run per 100 ms): it draws less than the film and the
        /// two take turns on the GPU.</summary>
        public const double CheckShare = 0.2;
        /// <summary>Share of Fill in which the film grows; the rest of the way the check shrinks and work heavier than a game comes on top.</summary>
        private const double FilmPart = 0.3;

        /// <summary>0 = the check alone, 1 = the 3D film and its extra work flat out next to a small check. Under 0 the light load (the laptop profile's
        /// full load) runs flat out instead and takes over from the check, down to its smallest share at -1.
        /// Why: the check alone already sits at the power limit of a 140 W RTX 5070 Ti laptop at ~2535 MHz / 935 mV, so no clock above
        /// that could be tested, while light games run 2745 MHz there. The rule stays the same: the heaviest load that fits.</summary>
        public double Fill { get; private set; }
        public const double Min = -1;
        /// <summary>The 3D window draws the light load.</summary>
        public bool Light { get { return Fill < 0; } }
        /// <summary>How much of the time the 3D window draws.</summary>
        public double Draw { get { return Light ? 1.0 : Film; } }

        /// <summary>One of the two loads always runs flat out. With both part-time the GPU idled for moments, its clock
        /// sagged 20-90 MHz at half the power limit, and that looked like too much load (measured, 5070 Ti laptop). The two
        /// take turns on the GPU, so the current also steps up and down many times a second, as between a game's frames.</summary>
        public double Film { get { return Math.Max(0.15, Math.Min(1.0, Fill / FilmPart)); } }   // never 0: its pictures must keep counting, and at 0.05 the film stutters (7 a second)
        /// <summary>Work heavier than a game on top of the film, in the last part of the way up.</summary>
        public double Extra { get { return Fill <= FilmPart ? 0 : (Fill - FilmPart) / (1.0 - FilmPart); } }
        public double CheckDuty { get { return Light ? 1.0 - (1.0 - CheckShare) * Math.Min(1.0, -Fill) : Fill <= FilmPart ? 1.0 : 1.0 - (1.0 - CheckShare) * (Fill - FilmPart) / (1.0 - FilmPart); } }

        private int _wait, _best, _prev, _floor;
        /// <summary>A share the clock slipped at is not tried again for RetryTicks. Up to 0.3.13.1 the share climbed straight back: the
        /// clock was under the asked one for more than half of the step, and its median read as "power limit" (860 mV / 2520 MHz
        /// ran 2482 at a share going 0 - 0.2 - 0; most of a 140 W laptop's limits were exactly this).</summary>
        private double _cap = 1; private int _held;
        public const int RetryTicks = 20;

        /// <summary>The last Tick lowered the share before the step ever reached the clock under test: what ran until now was
        /// too much load for it and says nothing about the clock. The step starts its time and its readings over.</summary>
        public bool StartOver { get; private set; }

        /// <summary>A new step starts a little under where the last one settled (it usually asks for more clock); into the light
        /// shader only Tick goes. floorMhz:
        /// the lowest clock that still counts as reaching the clock under test (0 = none).</summary>
        public void NewStep(int floorMhz) { Back(); Fill = Math.Max(Light ? Min : 0, Fill - Up); _wait = 3; _best = _prev = 0; _floor = floorMhz; _cap = 1; _held = 0; }

        /// <summary>Back to the check alone (warm-up, stock reading, cool-down). The cold check's burst: floorMhz as in NewStep, and the
        /// share the confirm run settled on when that was a light one. Its full half lasts 12 s: from the check alone the share did not
        /// come down in time, and every voltage over ~120 W (of 140) ended as "cold: not reached".</summary>
        public void Reset(int floorMhz = 0, double share = 0) { _kept = double.NaN; Fill = Math.Max(Min, Math.Min(0, share)); _wait = _best = _prev = 0; _floor = floorMhz; _cap = 1; _held = 0; }

        /// <summary>The end of a confirm run: this share whatever the clock does, 0 = the check alone, 1 = the heaviest. The step's own
        /// share is kept for the next step.</summary>
        public void Heavier(double share) { if (double.IsNaN(_kept)) _kept = Fill; Fill = Math.Max(0, Math.Min(1, share)); }
        public void Back() { if (!double.IsNaN(_kept)) Fill = _kept; _kept = double.NaN; }
        private double _kept = double.NaN;

        /// <summary>One reading at full load (every 500 ms). True = Fill changed.</summary>
        public bool Tick(Sample s, int pauseAtC)
        {
            StartOver = false;
            if (s == null || s.CoreMhz <= 0) return false;
            // two readings in a row: one odd reading neither sets the step's best nor counts as a slip
            int low = _prev > 0 ? Math.Min(_prev, s.CoreMhz) : 0, high = Math.Max(_prev, s.CoreMhz); _prev = s.CoreMhz;
            if (low > _best) _best = low;
            // Under the floor counts from the first reading on. Up to 0.3.12.1 only once the step had reached it: a step that
            // began over the power limit kept its load to the end and was written down as the GPU's limit (a 140 W RTX 5070 Ti
            // laptop: asked 2775 MHz, 2572 for 30 s, every voltage "power-limited" and max OC under the stock clock).
            bool slip = _best > 0 && (high < _best - SlipMhz || high < _floor), never = _best < _floor;
            bool hot = pauseAtC > 0 && s.TempC >= pauseAtC - HotMarginC;
            if (_wait > 0) { _wait--; return false; }   // the last change must show first (the power reading is a ~1 s average)
            double was = Fill;
            if (slip || hot)
            {
                if (slip) { _cap = Math.Max(Min, Math.Min(_cap, Fill) - Up); _held = 0; }
                // Heat alone never goes under the check alone: only a clock that can't be reached needs the light load.
                Fill = Math.Max(slip ? Min : Math.Min(Fill, 0), Fill - (slip && never ? 2 * Down : Down)); _wait = 4;
                StartOver = slip && never && Fill != was;   // at Min there is nothing left to take off: the step runs out and is a limit
                return Fill != was;
            }
            bool full = s.PowerLimitW > 0 && s.PowerW >= s.PowerLimitW * FullShare;
            bool warm = pauseAtC > 0 && s.TempC >= pauseAtC - WarmMarginC;
            if (full || warm) return false;
            if (Fill >= _cap - 0.001)
            {
                if (_cap >= 1 || ++_held < RetryTicks) return false;
                _cap = Math.Min(1, _cap + Up); _held = 0;   // one more try: the slip may have been a moment's
            }
            Fill = Math.Min(_cap, Fill + Up); _wait = 1;
            return Fill != was;
        }
    }
}
