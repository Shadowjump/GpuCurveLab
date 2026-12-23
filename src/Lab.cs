using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GpuLab
{
    /// <summary>One profile phase: a load level held for a time; the summary uses only the settled tail.</summary>
    internal sealed class Phase
    {
        public string Name; public double Intensity; public int Seconds; public int SettleSeconds;
        public int MedMhz, MedMv, MedTempC, MaxTempC; public double MedW; public string MainLimit = "";
        public int MedLoadPct = -1;   // NVML GPU utilisation, median of the settled tail; -1 = unknown (profiles before 2026-12-15)
        public List<Sample> Samples = new List<Sample>();
    }

    internal static class Profile
    {
        public const string Full = "Full", Heavy = "Heavy";

        /// <summary>Idle → light → medium → full (long, so temps and power settle like a long gaming session) → heavy: the scan's
        /// own test load. Full finds the voltage the scan is planned around, heavy the clock its results are compared with.</summary>
        public static List<Phase> Plan()
        {
            return new List<Phase>
            {
                new Phase { Name = "Idle",   Intensity = 0,    Seconds = 15,  SettleSeconds = 5 },
                new Phase { Name = "Light",  Intensity = 0.3,  Seconds = 45,  SettleSeconds = 20 },
                new Phase { Name = "Medium", Intensity = 0.6,  Seconds = 45,  SettleSeconds = 20 },
                new Phase { Name = Full,     Intensity = 1.0,  Seconds = 240, SettleSeconds = 120 },
                new Phase { Name = Heavy,    Intensity = 1.0,  Seconds = 90,  SettleSeconds = 45 },
            };
        }

        public static void Summarize(Phase p)
        {
            DateTime start = p.Samples.Count > 0 ? p.Samples[0].Time : DateTime.Now;
            var tail = p.Samples.Where(s => (s.Time - start).TotalSeconds >= p.SettleSeconds).ToList();
            if (tail.Count == 0) tail = p.Samples;
            if (tail.Count == 0) return;
            p.MedMhz = Median(tail.Where(s => s.CoreMhz > 0).Select(s => s.CoreMhz));   // 0 = no reading
            p.MedMv = Median(tail.Where(s => s.VoltageMv > 0).Select(s => s.VoltageMv));
            p.MedTempC = Median(tail.Select(s => s.TempC));
            p.MaxTempC = tail.Max(s => s.TempC);
            p.MedW = MedianD(tail.Select(s => s.PowerW));
            var busy = tail.Where(s => s.LoadPct >= 0).Select(s => s.LoadPct).ToList();
            p.MedLoadPct = busy.Count > 0 ? Median(busy) : -1;   // unknown stays unknown: FullLoadProblem then uses the curve check only
            var reasons = tail.Select(s => Nvml.ReasonText(s.Reasons & ~0x400UL)).GroupBy(x => x).OrderByDescending(g => g.Count()).First();
            p.MainLimit = reasons.Key == "none" ? "no limit (voltage/boost)" : reasons.Key;
        }

        /// <summary>The full phase must keep the GPU this busy, or its clock is not the GPU's real full-load clock: a GPU
        /// left idle between frames clocks far below its curve with no limit reported (issue #1: RTX 5050 laptop,
        /// 1410 MHz @ 825 mV, 24 of 55 W, stock curve 2212 MHz there).</summary>
        public const int MinFullLoadPct = 90;
        /// <summary>...or the clock must reach this share of the stock curve at the voltage it ran at (no limit reported).</summary>
        public const double MinCurveShare = 0.85;

        /// <summary>Why the full phase is not the GPU's real full-load point (null = fine). A power-, heat- or HW-limited
        /// run is always fine: that limit is what it meets in games too. stockMhzAtMv: stock curve clock at the phase's
        /// voltage (0 = unknown).</summary>
        public static string FullLoadProblem(Phase full, int stockMhzAtMv)
        {
            string l = full.MainLimit ?? "";
            if (l.Contains("power") || l.Contains("thermal") || l.Contains("HW slowdown")) return null;
            if (full.MedLoadPct >= 0 && full.MedLoadPct < MinFullLoadPct)
                return "the full load kept the GPU only " + full.MedLoadPct + "% busy";
            if (stockMhzAtMv > 0 && full.MedMhz > 0 && full.MedMhz < stockMhzAtMv * MinCurveShare)
                return "the GPU ran at " + full.MedMhz + " MHz, far below the " + stockMhzAtMv + " MHz its curve gives at " + full.MedMv + " mV, with nothing reported holding it back";
            return null;
        }

        public static int Median(IEnumerable<int> v) { var a = v.OrderBy(x => x).ToList(); return a.Count == 0 ? 0 : a[a.Count / 2]; }
        public static double MedianD(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToList(); return a.Count == 0 ? 0 : a[a.Count / 2]; }
    }

    /// <summary>
    /// What profile.txt says this GPU runs at on its stock curve. The full phase of a laptop's profile is a light load, the
    /// scan's is heavy: at a power limit the two settle far apart (RTX 5070 Ti laptop, 140 W: 2692 MHz against 2535). Up to
    /// 0.3.13 scan results were compared with the light one, so a good result read "-210 MHz" and "same speed" found nothing.
    /// </summary>
    internal struct UsualLoad
    {
        public int Mv, Mhz;             // full phase: the voltage range of the scan is planned around it. 0 = not profiled
        public int HeavyMv, HeavyMhz;   // heavy phase: 0 = not measured (profiles up to 0.3.13, or the load would not run)

        /// <summary>The scan proved the full phase's own clock (Smart.SameSpeed finds it), so results are compared with that one.</summary>
        public bool FullProven;

        /// <summary>The heavy load really runs slower. Within the clock's own wobble the two are the same.</summary>
        public bool HeavySlower { get { return Mhz > 0 && HeavyMv > 0 && HeavyMhz > 0 && HeavyMhz < Mhz - LoadFill.SlipMhz; } }
        /// <summary>Results are compared with the heavy load: only when no voltage holds the clock light games reach at stock.</summary>
        public bool HeavyCounts { get { return HeavySlower && !FullProven; } }
        /// <summary>The stock point scan results are compared with: like with like.</summary>
        public int RefMv { get { return HeavyCounts ? HeavyMv : Mv; } }
        public int RefMhz { get { return HeavyCounts ? HeavyMhz : Mhz; } }

        public static UsualLoad Parse(IEnumerable<string> profileLines)
        {
            var u = new UsualLoad();
            foreach (string l in profileLines ?? new string[0])
            {
                string[] f = l.Split(' ');
                if (f[0] == "typical" && f.Length >= 3) { Inv.TryInt(f[1], out u.Mv); Inv.TryInt(f[2], out u.Mhz); }
                else if (f[0] == "phase" && f.Length >= 4 && f[1] == Profile.Heavy) { Inv.TryInt(f[2], out u.HeavyMhz); Inv.TryInt(f[3], out u.HeavyMv); }
            }
            return u;
        }
    }

    /// <summary>A voltage point the scanner tests, and what it found so far (rebuilt from the journal on every start).</summary>
    internal sealed class ScanPoint
    {
        public int Slot, VoltageMv, StockMhz;   // stock clock at this voltage
        public int PassMhz;                      // highest clock that passed (0 = none yet)
        public int FailMhz;                      // lowest clock that was unstable (0 = none yet)
        public int LimitMhz;                     // lowest clock the GPU could not reach at all (power / heat limit; 0 = none)
        public int ConfirmedMhz;                 // PassMhz that also survived the long confirm run
        public int StableMhz;                    // final result (0 = not finished / nothing)
        public string StartedKind; public int StartedMhz;   // last TEST / CONFIRM started; survives a PAUSE (the step repeats)
        /// <summary>Every 2-minute confirm run that passed, with the voltage the GPU REALLY ran at. This, not the row's
        /// planned voltage, is what the recommendations, the Apply check and Flatten read (Smart.ProvenAt).</summary>
        /// The scan thread changes it while the UI thread draws it: change it only under lock (Proofs), read ProofList (audit N-03).
        public readonly List<Proof> Proofs = new List<Proof>();
        public Proof[] ProofList { get { lock (Proofs) return Proofs.ToArray(); } }
        /// <summary>SKIP line's clock: nothing above this clock, proven at a lower voltage, ran here. 0 = skipped for another reason.</summary>
        public int AsLowerMhz;
        public int LiveMv;                       // voltage the GPU really ran at in the best passing step
        public string Pending;                   // "TEST"/"CONFIRM" started, no result yet
        public string State = "planned";        // planned / testing / done / failed / limited
        public int HotMhz;                       // clock the GPU really ran in the confirm run of ConfirmedMhz (0 = unknown)
        public double LoadShare;                 // LoadFill share that confirm run settled on: the cold check starts from it (0 = the check alone)
        /// <summary>Cold check (end of the scan): the clock that also ran error-free on a cool GPU, at the full curve clock or,
        /// on a GPU that stays under its curve even cool, at least as fast as the confirm run really was (Search.ColdPassed).
        /// 0 = not checked. ColdReached false = it was slower than that even cool: no error, but nothing was shown either.</summary>
        public int ColdMhz; public bool ColdReached;
        /// <summary>Not reached under an older rule, so due for one more cold check: journal COLDNA (up to 0.3.3, cooled only to
        /// idle + 8 °C) and COLDNR (up to 0.3.9, only the full curve clock counted). Not reached now is COLDNH, which is final.</summary>
        public bool ColdOldRule;
        /// <summary>One of the voltages the user's range and step ask for. The others are only listed when the journal holds
        /// something for them: their results count (proofs, failures), but nothing more is tested there.</summary>
        public bool Scheduled = true;
        /// <summary>Still to be searched / cold-checked by the scan as it is set now.</summary>
        public bool Todo { get { return Scheduled && !Finished; } }
        public bool ColdDue { get { return Scheduled && NeedsCold; } }
        /// <summary>The journal holds something for this voltage (a result, a proof or an open step).</summary>
        public bool Touched { get { return State != "planned" || PassMhz > 0 || FailMhz > 0 || LimitMhz > 0 || Proofs.Count > 0 || Pending != null; } }
        /// <summary>The higher voltage the GPU ran at instead of this one, and the highest / lowest clock it did that at in a row.</summary>
        public int HighMv, HighFromMhz, HighToMhz;
        /// <summary>The same higher voltage while the clock went down 60 MHz or more, and nothing else seen here. 0 = no.</summary>
        public int StuckMv { get { return PassMhz == 0 && FailMhz == 0 && HighMv > 0 && HighFromMhz - HighToMhz >= 60 ? HighMv : 0; } }
        /// <summary>StuckMv is the lowest voltage this GPU runs at (RTX 5080: 800 mV, idle included). Only when the profile's idle
        /// voltage agrees: a GPU that jumps to its usual full-load voltage (issue 4: 1075 mV) runs far lower ones too. 0 = not seen.</summary>
        public int FloorMv { get { return Search.IdleMv > 0 && StuckMv > 0 && StuckMv <= Search.IdleMv + 5 ? StuckMv : 0; } }
        /// <summary>No test at this voltage ever gave a result.</summary>
        public bool Untried { get { return PassMhz == 0 && FailMhz == 0 && LimitMhz == 0; } }
        public bool Finished { get { return State == "done" || State == "failed" || State == "limited"; } }
        public bool NeedsCold { get { return State == "done" && StableMhz > 0 && (ColdMhz < StableMhz || ColdOldRule); } }
        /// <summary>The voltage a result really holds for: the planned one, or the higher one the GPU ran at ("ran at X mV").</summary>
        public int ProvenMv { get { return Math.Max(VoltageMv, LiveMv); } }
        public double MhzPerMv { get { return StableMhz > 0 && VoltageMv > 0 ? (double)StableMhz / VoltageMv : 0; } }
        public void Clear() { PassMhz = FailMhz = LimitMhz = ConfirmedMhz = StableMhz = LiveMv = StartedMhz = ColdMhz = AsLowerMhz = HighMv = HighFromMhz = HighToMhz = HotMhz = 0; ColdReached = ColdOldRule = false; Pending = StartedKind = null; lock (Proofs) Proofs.Clear(); State = "planned"; }
    }

    /// <summary>A clock that survived the long confirm run, at the voltage the GPU really ran it.</summary>
    internal struct Proof { public int Mv, Mhz; }

    internal struct NextStep
    {
        public string Kind;   // TEST / CONFIRM (run it), DONE / SKIP (write it, point is finished)
        public int Mhz; public string Note;
    }

    /// <summary>Which voltages the auto-tuner tests (settings).</summary>
    internal sealed class ScanRange
    {
        public int FromMv, ToMv;                            // 0 = automatic: BelowUsualMv under the usual voltage / the usual voltage
        public int BelowUsualMv = Search.DefaultBelowUsualMv;
        public int StepMv = Search.PlanStepMv;              // 25 = normal, 12 = plus the voltages between, 5 = every point of the curve
        public const int MinStepMv = 5, MaxStepMv = 50, FineStepMv = 12;
    }

    /// <summary>The auto-tuner's steps and test lengths (Settings, Test options…). As with the memory scan: steps can only be
    /// made smaller and tests longer than the defaults. The smallest step is always one 15 MHz clock step.</summary>
    internal sealed class ScanTuning
    {
        public int CoarseMhz = Search.CoarseMhz, MaxBelowMhz = Search.MaxBelowStockMhz, StepSeconds = 30, ConfirmSeconds = 120;
        public ScanTuning Clamp()
        {
            CoarseMhz = Math.Max(15, Math.Min(60, Search.Bin(CoarseMhz)));
            MaxBelowMhz = Math.Max(60, Math.Min(900, Search.Bin(MaxBelowMhz)));
            StepSeconds = Math.Max(30, Math.Min(600, StepSeconds)); ConfirmSeconds = Math.Max(120, Math.Min(3600, ConfirmSeconds));
            return this;
        }
        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture, "climb step {0} MHz, lowest clock stock -{1} MHz, test {2} s, confirm {3} s", CoarseMhz, MaxBelowMhz, StepSeconds, ConfirmSeconds);
        }
    }

    /// <summary>
    /// The search for one voltage, as pure functions over ScanPoint so the live scan and the journal replay can never
    /// disagree: every change to a point goes through Apply (the engine writes the line, then applies it; replay applies
    /// the same lines), and Next decides the following step from the point alone.
    ///   start at max(stock, hint); +60 MHz while passing; then halve the gap between the highest pass and the lowest
    ///   fail / not-reached clock down to one 15 MHz bin; a failing start steps down 60 MHz; then a long confirm run.
    /// </summary>
    internal static class Search
    {
        public const int CoarseMhz = 60, FineMhz = 15, MaxBelowStockMhz = 300;
        // Past stock + SlowAboveStockMhz the climb takes smaller steps: a big jump deep into the unstable zone can hang
        // the GPU so hard that Windows cannot reset the driver and the PC needs a hard reset (it happened in testing).
        public const int SlowAboveStockMhz = 150, SlowStepMhz = 30;
        // Past stock + CarefulAboveStockMhz: one clock bin per step, however high the user sets the ceiling.
        public const int CarefulAboveStockMhz = 300;
        // The ceiling itself (how far above stock the scan may go) is the user's setting; this is its default.
        public const int DefaultMaxAboveStockMhz = 300;
        // The scan covers the voltages from this far below the usual full-load voltage up to it (user setting), one
        // point every PlanStepMv.
        public const int DefaultBelowUsualMv = 200, MinBelowUsualMv = 25, MaxBelowUsualMv = 200, PlanStepMv = 25;   // the automatic range; ScanRange.FromMv / ToMv replace it
        // Safety margin (user setting): applied clocks sit this far under what the scan proved, in whole clock bins.
        public const int DefaultMarginMhz = 15, MaxMarginMhz = 105;
        public static int ClampMargin(int mhz) { return Math.Max(DefaultMarginMhz, Math.Min(MaxMarginMhz, (int)Math.Round(mhz / 15.0) * 15)); }

        /// <summary>The voltage the GPU idled at in the profile, 0 = unknown (see ScanPoint.FloorMv).</summary>
        public static volatile int IdleMv;

        public static int Bin(int mhz) { return (int)Math.Round(mhz / (double)FineMhz) * FineMhz; }
        private static int MinNz(int a, int b) { return a == 0 ? b : b == 0 ? a : Math.Min(a, b); }

        /// <param name="hint">stable clock of the voltage below (clocks only rise with voltage), 0 = none</param>
        /// <param name="maxAboveStock">highest offset worth trying / the driver allows</param>
        /// <param name="minMhz">lowest flat clock the driver's offset range can express, 0 = unknown</param>
        /// <param name="coarse">the climb's step (the user's, 60 at most)</param>
        /// <param name="maxBelow">how far below stock the search goes before it gives up on a voltage</param>
        /// <param name="proven">clock proven at this voltage or lower by other rows (Smart.ProvenBelow), 0 = none: only clocks above it are tested</param>
        public static NextStep Next(ScanPoint sp, int hint, int maxAboveStock, int minMhz, int coarse = CoarseMhz, int maxBelow = MaxBelowStockMhz, int proven = 0)
        {
            int lo = sp.PassMhz, hi = MinNz(sp.FailMhz, sp.LimitMhz);
            int floor = Math.Max(sp.StockMhz - maxBelow, minMhz);
            int ceil = sp.StockMhz + maxAboveStock;
            // Results above the ceiling (older journals, or a lower ceiling now) are ignored: a pass up there still
            // proves the ceiling, a fail up there says nothing about it.
            if (lo > ceil) lo = (ceil / FineMhz) * FineMhz;
            if (hi > ceil) hi = 0;
            // A lower voltage already proved a clock at least as high as this row's own best. The points under this one are
            // raised to it, so testing it (or less) again only runs the lower voltage a second time: on an RTX 5090 laptop the
            // rows 865-940 mV all ran at 855 mV, missed the 2520 proven there by one bin and searched DOWN from it.
            if (proven > 0 && lo <= proven && sp.FloorMv == 0)
            {
                int ceilBin = (ceil / FineMhz) * FineMhz, from = Math.Min(proven, ceilBin), over = from - sp.StockMhz;
                int up = over >= CarefulAboveStockMhz ? FineMhz : over >= SlowAboveStockMhz ? Math.Min(coarse, SlowStepMhz) : coarse;
                int f = hi == 0 ? Math.Min(Bin(Math.Max(sp.StockMhz, hint)), ceilBin) : Math.Min(Bin(hi - coarse), hi - FineMhz);
                if (f <= from && hi == 0) f = Math.Min(Bin(from + up), ceilBin);
                else if (f <= from && hi - from > FineMhz) f = Math.Min(Math.Max(Bin(from + (hi - from) / 2), from + FineMhz), Bin(from + up));
                if (f > from && f >= minMhz && (hi == 0 || f < hi)) return Make("TEST", f, "");
                // Its own result under the proven clock (an older scan, then a power limit right above it) is not the answer.
                return lo >= proven && sp.ConfirmedMhz == lo ? Make("DONE", lo, "confirmed")
                                                       : Make("SKIP", proven, "nothing above the " + proven + " MHz a lower voltage already proved");
            }
            if (lo == 0)
            {
                int f = hi == 0 ? Bin(Math.Max(sp.StockMhz, hint)) : Bin(hi - coarse);
                if (hi == 0 && f > ceil) f = Bin(ceil - FineMhz);
                if (hi != 0 && f >= hi) f = hi - FineMhz;
                if (sp.FloorMv > 0) return Make("SKIP", 0, "this GPU runs at " + sp.FloorMv + " mV at least");
                if (f < floor)
                    return sp.Untried ? Make("SKIP", 0, "not tested: this GPU can't be held at clocks under " + minMhz + " MHz")
                         : sp.StuckMv > 0 ? Make("SKIP", 0, "ran at " + sp.StuckMv + " mV instead, at every clock tried")
                         : sp.FailMhz == 0 && sp.LimitMhz != 0 ? Make("SKIP", 0, "could not be reached (power or heat limit)")
                                                               : Make("DONE", 0, "unstable even well below stock");
                return Make("TEST", f, "");
            }
            // Done once the next step has no room (ceiling or a known fail right above); the best pass gets a long confirm first.
            NextStep end = sp.ConfirmedMhz == lo ? Make("DONE", lo, "confirmed") : Make("CONFIRM", lo, "");
            int above = lo - sp.StockMhz;
            int step = above >= CarefulAboveStockMhz ? FineMhz : above >= SlowAboveStockMhz ? Math.Min(coarse, SlowStepMhz) : coarse;
            if (hi == 0)
            {
                // The last step lands ON the ceiling (its clock bin), not short of it.
                int f = Math.Min(Bin(lo + step), (ceil / FineMhz) * FineMhz);
                return f <= lo ? end : Make("TEST", f, "");
            }
            if (hi - lo <= FineMhz) return end;
            int mid = Bin(lo + (hi - lo) / 2);
            if (mid <= lo) mid = lo + FineMhz;
            if (above >= SlowAboveStockMhz) mid = Math.Min(mid, Bin(lo + step));   // no big jumps toward a far-away fail up here
            return mid >= hi ? end : Make("TEST", mid, "");
        }

        private static NextStep Make(string kind, int mhz, string note) { return new NextStep { Kind = kind, Mhz = mhz, Note = note }; }

        /// <summary>Passes at or above a bad clock stop counting, but a confirmed clock below it stays the floor.</summary>
        private static void Drop(ScanPoint sp, int mhz)
        {
            if (sp.ConfirmedMhz >= mhz) sp.ConfirmedMhz = 0;
            if (sp.PassMhz >= mhz) sp.PassMhz = sp.ConfirmedMhz;
        }

        /// <summary>"At the clock": within half a bin of it (readings are not bin-exact), for this many seconds, not one peak reading.</summary>
        public const int ColdReachMhz = 8; public const double ColdHoldSeconds = 8;

        /// <summary>The lowest clock a cold pass may be at: what the confirm run of this result really ran, when known and
        /// believable (a step passes at most two bins under its clock). Else the full clock.</summary>
        public static int ColdNeedMhz(ScanPoint sp)
        {
            return sp.ConfirmedMhz == sp.StableMhz && sp.HotMhz >= sp.StableMhz - 30 && sp.HotMhz < sp.StableMhz ? sp.HotMhz : sp.StableMhz;
        }

        /// <summary>
        /// The verdict on a cold burst without errors. Held at the full clock = pass. Some GPUs never get there: an RTX 5090
        /// laptop ran 15-38 MHz under its curve at 40 °C and every row ended "not reached". There, a cold run at least as fast
        /// as the hot one is what can be shown, and it counts. But a GPU that touched the full clock can run it: the first try
        /// is then repeated ('last' false) before the hot clock is good enough.
        /// </summary>
        public static bool ColdPassed(int mhz, int reachedMhz, double heldFull, double heldHot, bool last)
        {
            return heldFull >= ColdHoldSeconds || (heldHot >= ColdHoldSeconds && (last || reachedMhz < mhz - ColdReachMhz));
        }

        /// <param name="liveMhz">PASS: the clock the step really ran at, 0 = unknown</param>
        public static void Apply(ScanPoint sp, string kind, int mhz, int liveMv, int liveMhz = 0)
        {
            switch (kind)
            {
                case "TEST":
                case "CONFIRM":
                    sp.Pending = kind; sp.StartedKind = kind; sp.StartedMhz = mhz; if (!sp.Finished) sp.State = "testing"; break;
                case "COLD":
                    // a cold-check burst started (end of the scan): open like a TEST, so a crash in it counts as a FAIL
                    sp.Pending = kind; break;
                case "RUN":
                    // a pick's own curve runs under a game-like load (end of the scan): a crash or an error counts like the cold check's
                    sp.Pending = "COLD"; break;
                case "COLDOK":
                case "COLDNA":
                case "COLDNR":
                case "COLDNH":
                    if (sp.Pending == "COLD" || sp.Pending == null) { sp.ColdMhz = mhz; sp.ColdReached = kind == "COLDOK"; sp.ColdOldRule = kind == "COLDNA" || kind == "COLDNR"; }
                    sp.Pending = null; break;
                case "PASS":
                    if (mhz >= sp.PassMhz) { sp.PassMhz = mhz; if (liveMv > 0) sp.LiveMv = liveMv; }
                    // A confirm can be at a clock below the best short pass (capped by the ceiling): it becomes the pass.
                    // After a PAUSE the repeated step's own CONFIRM line can be missing from the journal (seen once):
                    // the pass still belongs to the confirm that was started for this clock.
                    if (sp.Pending == "CONFIRM" || (sp.Pending == null && sp.StartedKind == "CONFIRM" && sp.StartedMhz == mhz))
                    {
                        sp.PassMhz = mhz; sp.ConfirmedMhz = mhz; sp.HotMhz = liveMhz; if (liveMv > 0) sp.LiveMv = liveMv;
                        lock (sp.Proofs) sp.Proofs.Add(new Proof { Mv = liveMv > 0 ? liveMv : sp.VoltageMv, Mhz = mhz });
                    }
                    sp.Pending = sp.StartedKind = null; break;
                case "FAIL":
                    // A cold check failing on a finished point: it was only stable hot. The point is searched again
                    // below that clock (the fail is the new upper bound) and cold-checked again.
                    if (sp.Pending == "COLD") { sp.State = "testing"; sp.StableMhz = 0; sp.ColdMhz = 0; sp.ColdReached = sp.ColdOldRule = false; }
                    sp.FailMhz = MinNz(sp.FailMhz, mhz);
                    Drop(sp, mhz);   // a pass at or above an unstable clock no longer counts
                    lock (sp.Proofs) sp.Proofs.RemoveAll(p => p.Mhz >= mhz);
                    sp.Pending = sp.StartedKind = null; break;
                case "LIMIT":
                    // liveMv is only given when the GPU ran at a higher voltage than this one (see FloorMv)
                    if (liveMv <= 0) sp.HighMv = 0;
                    else if (sp.HighMv > 0 && Math.Abs(liveMv - sp.HighMv) <= 5 && mhz < sp.HighToMhz) sp.HighToMhz = mhz;
                    else { sp.HighMv = liveMv; sp.HighFromMhz = sp.HighToMhz = mhz; }
                    sp.LimitMhz = MinNz(sp.LimitMhz, mhz);
                    Drop(sp, mhz);   // a ceiling, not instability: earlier 2-minute proofs stay
                    sp.Pending = sp.StartedKind = null; break;
                case "DONE":
                    // Until 0.3.7 a voltage whose clocks are too low to hold (no clock cap, see _minMhz) was written down as
                    // "unstable even well below stock" without one test. That is no result: the voltage is still open.
                    if (mhz <= 0 && sp.Untried) { sp.Pending = null; break; }
                    sp.StableMhz = mhz; sp.State = mhz > 0 ? "done" : "failed"; sp.Pending = null; break;
                case "SKIP":
                    sp.StableMhz = 0; sp.AsLowerMhz = mhz; sp.State = "limited"; sp.Pending = null; break;
                default:   // STOP / PAUSE: the step did not finish and says nothing about stability
                    sp.Pending = null; if (kind != "PAUSE") sp.StartedKind = null; break;
            }
        }
    }

    /// <summary>One scan at a time on this PC. Other tuning tools can test this mutex to stay off the GPU while a scan runs.</summary>
    internal static class ScanLock
    {
        public const string Name = @"Global\GpuCurveLab.Scan";

        /// <summary>ms to wait for it. HeldElsewhere has to take the lock for a moment to look: without a wait, two processes looking
        /// at once took each other for a scan (a reapply was then skipped, a scan refused to start). A real scan keeps it.</summary>
        public const int Wait = 50;

        /// <summary>True while another thread or process is scanning: its last journal line is a running step, not a crash.</summary>
        public static bool HeldElsewhere()
        {
            try
            {
                using (var m = new Mutex(false, Name))
                {
                    bool got;
                    try { got = m.WaitOne(Wait); } catch (AbandonedMutexException) { got = true; }
                    if (got) m.ReleaseMutex();
                    return !got;
                }
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// "A lab window is inside its own 60 s crash guard." The startup / wake reapply reads the guard marker in
    /// gpu-curve.txt as "the PC died within 60 s of an apply". A wake or logon while the open window had just applied
    /// something tripped it with no crash at all: reapply switched itself off and removed its task (audit FB-02). The
    /// window holds this named event while its guard runs; it goes away with the process, so a PC or a lab that really
    /// died still counts. An event, not a mutex: the guard is started and ended from different threads.
    /// </summary>
    internal static class GuardSignal
    {
        public const string Name = @"Global\GpuCurveLab.Guard";
        private static readonly object Gate = new object();
        private static EventWaitHandle _held;

        public static void Hold()
        {
            lock (Gate)
            {
                if (_held != null) return;
                try { _held = new EventWaitHandle(false, EventResetMode.ManualReset, Name); } catch { }
            }
        }

        public static void Release()
        {
            lock (Gate)
            {
                if (_held == null) return;
                try { _held.Close(); } catch { }
                _held = null;
            }
        }

        /// <summary>Another process holds the signal (this one does not).</summary>
        public static bool HeldElsewhere() { lock (Gate) if (_held != null) return false; return Exists(Name); }

        public static bool Exists(string name)
        {
            try { using (EventWaitHandle.OpenExisting(name)) return true; }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }   // it is there, held by a process this one may not open
            catch { return false; }
        }
    }

    /// <summary>
    /// The "smart" part. The useful undervolt is: keep the clock the GPU actually reaches in long full load
    /// (power / heat limited) but at a lower voltage, so the same performance costs less power (cooler, quieter, and
    /// under a power limit it then clocks higher). So the scan tests voltages from 200 mV (or the range the user set) below the usual full-load
    /// voltage up to it, finds the highest stable clock at each, and recommends:
    ///  - "Same speed, less power": the lowest voltage whose stable clock reaches the usual full-load clock + the margin.
    ///  - "Best efficiency": the tested point with the most MHz per mV (the knee of the stable curve).
    /// </summary>
    internal static class Smart
    {
        /// <summary>The voltages a range and step ask for, low to high. The automatic range with the normal (25) or finer (12)
        /// step gives exactly the voltages every version before 0.3.8 gave.</summary>
        private static List<CurvePoint> Schedule(List<CurvePoint> curve, int typicalMv, ScanRange r)
        {
            int lo = typicalMv - Math.Max(Search.MinBelowUsualMv, r.BelowUsualMv), hi = typicalMv + 5;
            int from = r.FromMv > 0 ? r.FromMv : lo, to = r.ToMv > 0 ? r.ToMv : hi;
            // a range saved for another GPU or profile that holds no point of this curve: the automatic one
            if (curve.Any(p => p.VoltageMv >= from && p.VoltageMv <= to)) { lo = from; hi = to; }
            int step = Math.Max(ScanRange.MinStepMv, r.StepMv); bool fine = step == ScanRange.FineStepMv;
            if (fine) step = Search.PlanStepMv;
            var grid = new List<CurvePoint>(); int last = -100;
            foreach (CurvePoint p in curve)
            {
                if (p.VoltageMv < lo || p.VoltageMv > hi || p.VoltageMv - last < step) continue;
                grid.Add(p); last = p.VoltageMv;
            }
            if (!fine) return grid;
            var all = new List<CurvePoint>();
            for (int i = 0; i < grid.Count; i++)
            {
                all.Add(grid[i]);
                if (i + 1 == grid.Count) break;
                int a = grid[i].VoltageMv, b = grid[i + 1].VoltageMv, mid2 = a + b;   // 2 × the midpoint: no rounding
                // the real curve point closest to halfway (points sit 5–10 mV apart); ties go to the lower voltage
                CurvePoint m = curve.Where(p => p.VoltageMv > a && p.VoltageMv < b).OrderBy(p => Math.Abs(2 * p.VoltageMv - mid2)).ThenBy(p => p.VoltageMv).FirstOrDefault();
                if (m != null) all.Add(m);
            }
            return all;
        }

        /// <summary>
        /// Every point of the curve, the ones to test marked Scheduled. Replay the journal into this, then keep Visible().
        /// </summary>
        public static List<ScanPoint> PlanScan(List<CurvePoint> curve, int typicalMv, ScanRange r)
        {
            var plan = new List<ScanPoint>();
            if (curve == null || curve.Count == 0) return plan;
            if (typicalMv <= 0) return plan;   // not profiled: the plan is built around the voltage THIS GPU really runs at, never a guess
            var want = new HashSet<int>(Schedule(curve, typicalMv, r).Select(p => p.Slot));
            foreach (CurvePoint p in curve) plan.Add(new ScanPoint { Slot = p.Slot, VoltageMv = p.VoltageMv, StockMhz = p.BaseMhz, Scheduled = want.Contains(p.Slot) });
            return plan;
        }

        /// <summary>
        /// The plan everyone uses: the scheduled voltages, plus any other that the journal holds something for. So the range
        /// and step decide what is scanned, never what is proven (or failed): a result stays usable (Apply, reapply, picks)
        /// after a change of range, step or profile. Until 0.3.7 results outside the range dropped out of all of them.
        /// </summary>
        public static List<ScanPoint> Visible(List<ScanPoint> replayedFullPlan)
        {
            return replayedFullPlan.Where(p => p.Scheduled || p.Touched).ToList();
        }

        // ----- what is really proven, and the three recommendations built on it -----
        // A row's planned voltage is NOT what its result holds for: the GPU often ran a step at a higher voltage (the
        // "885 mV" 2790 MHz ran at 910 mV). So everything below reads the proofs: clock + real voltage of each confirm run.

        /// <summary>Highest clock that passed a 2-minute run at a real voltage of 'mv' or lower; 0 = nothing.
        /// Passes a later failure contradicts are left out (Refuted).</summary>
        public static int ProvenAt(List<ScanPoint> pts, int mv)
        {
            int best = 0;
            if (pts != null)
                foreach (ScanPoint sp in pts)
                    foreach (Proof p in sp.ProofList)
                        if (p.Mv <= mv && p.Mhz > best && !Refuted(pts, p)) best = p.Mhz;
            return best;
        }

        /// <summary>ProvenAt this row's voltage, by the other rows only: what the row doesn't have to test again.</summary>
        public static int ProvenBelow(List<ScanPoint> pts, ScanPoint row)
        {
            int best = 0;
            foreach (ScanPoint sp in pts)
                if (sp != row)
                    foreach (Proof p in sp.ProofList)
                        if (p.Mv <= row.VoltageMv && p.Mhz > best && !Refuted(pts, p)) best = p.Mhz;
            return best;
        }

        /// <summary>The row was skipped because of a lower voltage's clock that no longer counts (it failed its cold check,
        /// or later at a higher voltage): the row has to be searched after all.</summary>
        public static bool ProofGone(List<ScanPoint> pts, ScanPoint row)
        {
            return row.Scheduled && row.State == "limited" && row.AsLowerMhz > 0 && ProvenBelow(pts, row) < row.AsLowerMhz;
        }

        /// <summary>Stock itself, or less, failed at this voltage or a higher one. Without that a proven clock under stock says
        /// only that nothing better was proven here (power limit, or the row's test ran at a higher voltage).</summary>
        public static bool StockFailed(List<ScanPoint> pts, ScanPoint row)
        {
            return pts.Any(q => q.FailMhz > 0 && q.FailMhz <= row.StockMhz && q.VoltageMv >= row.VoltageMv);
        }

        /// <summary>
        /// A pass stops counting once the same clock, or a lower one, FAILED at that voltage or a higher one. More voltage
        /// never makes a clock less stable, so one of the two results is wrong, and the safe reading is the failure. (A row
        /// only drops its OWN passes on a fail: 2700 MHz passed at 850 mV was still handed to the 875 mV point after
        /// 2655 MHz had failed there; audit FB-01.) Only read here: the journal and the rows keep everything.
        /// </summary>
        public static bool Refuted(List<ScanPoint> pts, Proof p)
        {
            if (pts != null)
                foreach (ScanPoint q in pts)
                    if (q.FailMhz > 0 && q.FailMhz <= p.Mhz && q.VoltageMv >= p.Mv) return true;
            return false;
        }

        /// <summary>The one test every "is this safe" question goes through (Apply dialog, picks, tests).</summary>
        public static bool IsTested(List<ScanPoint> pts, int mv, int mhz) { return mhz <= ProvenAt(pts, mv); }

        /// <summary>A recommendation: the exact values the Use button fills in (margin already taken off).</summary>
        public sealed class Pick { public int Mv, Mhz, ProvenMhz; }

        private static List<Pick> Candidates(List<ScanPoint> pts, int marginMhz)
        {
            var l = new List<Pick>();
            foreach (ScanPoint sp in pts.OrderBy(p => p.VoltageMv))
            {
                int proven = ProvenAt(pts, sp.VoltageMv);
                if (proven > 0) l.Add(new Pick { Mv = sp.VoltageMv, Mhz = proven - marginMhz, ProvenMhz = proven });
            }
            return l;
        }

        /// <summary>
        /// The clock the GPU holds at stock (UsualLoad.RefMhz) at the lowest voltage that passed it plus the safety margin, like the other two picks. Null = no
        /// voltage did. Up to 0.3.11.1 the default margin asked for nothing extra (it can cost voltage: 885 mV passed 2730,
        /// usual 2722, and the pick went to 935 mV), so a pick could sit exactly at its proven clock: 1650 @ 737 mV on an
        /// RTX 3070 Ti laptop, where 1665 failed. Owner's choice 2026-12-22: the margin always counts.
        /// </summary>
        public static Pick SameSpeed(List<ScanPoint> pts, int typicalMhz, int marginMhz)
        {
            if (typicalMhz <= 0) return null;   // "same speed" means nothing before the GPU was profiled
            Pick c = Candidates(pts, marginMhz).FirstOrDefault(p => p.Mhz >= typicalMhz);
            return c == null ? null : new Pick { Mv = c.Mv, Mhz = typicalMhz, ProvenMhz = c.ProvenMhz };
        }

        /// <summary>Best efficiency: the most MHz per mV (the knee), ties to the lower voltage.</summary>
        public static Pick BestEfficiency(List<ScanPoint> pts, int marginMhz)
        {
            // MHz per mV, the table's column: the knee (lowest voltage that still buys a high clock). Was MHz per mV², which
            // always picked the lowest voltage however slow it was.
            return Candidates(pts, marginMhz).OrderByDescending(p => (double)p.Mhz / p.Mv).ThenBy(p => p.Mv).FirstOrDefault();
        }

        /// <summary>Max OC: the lowest voltage whose proven clock is within one clock bin of the highest proven clock.</summary>
        public static Pick MaxOc(List<ScanPoint> pts, int marginMhz)
        {
            List<Pick> c = Candidates(pts, marginMhz);
            if (c.Count == 0) return null;
            int top = c.Max(p => p.ProvenMhz);
            return c.First(p => p.ProvenMhz >= top - Search.FineMhz);
        }

        /// <summary>The three recommendations, in the order they are shown; null = none.</summary>
        public static Pick[] Picks(List<ScanPoint> pts, UsualLoad u, int marginMhz)
        {
            var c = new UsualLoad { Mv = u.Mv, Mhz = u.Mhz, HeavyMv = u.HeavyMv, HeavyMhz = u.HeavyMhz, FullProven = SameSpeed(pts, u.Mhz, marginMhz) != null };
            return new[] { SameSpeed(pts, c.RefMhz, marginMhz), BestEfficiency(pts, marginMhz), MaxOc(pts, marginMhz) };
        }

        /// <summary>The row whose confirm run a pick stands on (the lowest one). Null = none (then it is no pick).</summary>
        public static ScanPoint ProofRow(List<ScanPoint> pts, Pick p)
        {
            return pts.OrderBy(q => q.VoltageMv).FirstOrDefault(q => q.ProofList.Any(x => x.Mhz == p.ProvenMhz && x.Mv <= p.Mv && !Refuted(pts, x)));
        }

        /// <summary>Rough power of (mhz @ mv) against the usual full load, as a fraction (0.8 = 20 % less). 0 = unknown.</summary>
        public static double PowerVs(int mv, int mhz, int typicalMv, int typicalMhz)
        {
            if (typicalMv <= 0 || typicalMhz <= 0) return 0;
            return ((double)mv * mv * mhz) / ((double)typicalMv * typicalMv * typicalMhz);
        }

        /// <summary>A finished point that can go on under a (raised) ceiling. One clock bin of room does not count: the stock
        /// curve the ceiling is measured from reads a bin higher on a cooler GPU, and a finished scan then asked to continue.
        /// A pass above its result whose confirm was stopped counts too: the journal has no line that reopened the row.</summary>
        public static bool HasRoom(ScanPoint p, int maxAboveStock)
        {
            if (!p.Scheduled || p.State != "done" || p.PassMhz <= 0) return false;
            NextStep n = Search.Next(p, 0, maxAboveStock - Search.FineMhz, 0);
            return n.Kind == "TEST" || n.Kind == "CONFIRM" && n.Mhz > p.StableMhz;
        }

        /// <summary>The search of this row ended at the highest clock the user's setting allows, with nothing failed or
        /// unreachable up to there: the GPU may do more. One clock bin of slack, as in HasRoom.</summary>
        public static bool StoppedBySetting(ScanPoint p, int maxAboveStock)
        {
            if (p.State != "done" || p.StableMhz <= 0 || maxAboveStock <= 0) return false;
            int top = p.StockMhz + maxAboveStock;
            return p.StableMhz > top - 2 * Search.FineMhz && p.StableMhz <= top + Search.FineMhz
                && (p.FailMhz == 0 || p.FailMhz > top) && (p.LimitMhz == 0 || p.LimitMhz > top);
        }

        /// <summary>Reopens finished points that have room left under a (raised) ceiling. Returns how many.</summary>
        public static int Reopen(List<ScanPoint> pts, int maxAboveStock)
        {
            int n = 0;
            foreach (ScanPoint p in pts)
                if (HasRoom(p, maxAboveStock))
                { p.State = "testing"; p.StableMhz = 0; n++; }
            return n;
        }

        /// <summary>Stock curve efficiency: the voltage where MHz gained per extra mV drops below half its mid-curve value.</summary>
        public static CurvePoint StockKnee(List<CurvePoint> curve)
        {
            var c = curve.Where(p => p.BaseMhz > 400).ToList();
            if (c.Count < 10) return null;
            Func<int, double> slope = i => (double)(c[i + 1].BaseMhz - c[i].BaseMhz) / Math.Max(1, c[i + 1].VoltageMv - c[i].VoltageMv);
            double mid = 0; int n = 0;
            for (int i = c.Count / 4; i < c.Count / 2; i++) { mid += slope(i); n++; }
            mid /= Math.Max(1, n);
            for (int i = c.Count / 2; i < c.Count - 3; i++)
            {
                double s = (slope(i) + slope(i + 1) + slope(i + 2)) / 3;
                if (s < mid / 2) return c[i];
            }
            return null;
        }

        public static CurvePoint Anchor(List<CurvePoint> curve, int mv)
        {
            return curve == null ? null : curve.Where(p => p.VoltageMv <= mv).OrderByDescending(p => p.VoltageMv).FirstOrDefault();
        }

        /// <summary>A stock curve this far under what the GPU really ran is a wrong reading, not temperature (that moves it ~20 MHz).</summary>
        public const int LowReadMhz = 100;

        /// <summary>
        /// How many MHz too low this reading of the stock curve is, 0 = fine. Seen on an RTX 5070 Ti laptop: after a rest the
        /// driver gave 2475 MHz at 1020 mV, while the GPU ran 2700 there at stock, and after a load it gave ~2700. Offsets
        /// worked out from the low reading land that much too high under load, and "stock + 300" was only + 75.
        /// 'loaded' = the stock clocks as read under load (slot → MHz, null = never read); without it the profile's usual
        /// full-load point tells: at stock the GPU can't run above its own curve.
        /// </summary>
        public static int ReadsLowBy(List<CurvePoint> curve, IDictionary<int, int> loaded, int typicalMv, int typicalMhz)
        {
            if (curve == null || curve.Count == 0) return 0;
            int gap = 0;
            if (loaded != null)
            {
                var diff = new List<int>(); int v;
                foreach (CurvePoint p in curve.Skip(curve.Count / 2)) if (loaded.TryGetValue(p.Slot, out v)) diff.Add(v - p.BaseMhz);
                if (diff.Count > 0) gap = Profile.Median(diff);
            }
            else if (typicalMv > 0 && typicalMhz > 0)
            {
                CurvePoint a = Anchor(curve, typicalMv);
                if (a != null) gap = typicalMhz - a.BaseMhz;
            }
            return gap >= LowReadMhz ? gap : 0;
        }

        /// <summary>The curve with a too low reading corrected (ReadsLowBy): stock and effective clocks go up, offsets stay. Never
        /// lowers a point. The flat bottom (the idle clock) stays unless it was read under load. Same list when the reading is fine.</summary>
        public static List<CurvePoint> Lift(List<CurvePoint> curve, IDictionary<int, int> loaded, int typicalMv, int typicalMhz)
        {
            int gap = ReadsLowBy(curve, loaded, typicalMv, typicalMhz);
            if (gap == 0) return curve;
            int idle = curve.Min(p => p.BaseMhz);
            return curve.Select(p =>
            {
                int v, up = loaded != null && loaded.TryGetValue(p.Slot, out v) ? Math.Max(0, v - p.BaseMhz) : p.BaseMhz > idle ? gap : 0;
                return new CurvePoint { Slot = p.Slot, VoltageMv = p.VoltageMv, FreqMhz = p.FreqMhz + up, OffsetMhz = p.OffsetMhz };
            }).ToList();
        }

        /// <summary>
        /// Offsets (slot → MHz) for a flat curve: clock 'mhz' from the anchor (highest point ≤ 'mv') upwards, nothing
        /// higher. Points BELOW the anchor are never raised by guesswork: each keeps its stock clock, or the clock the scan
        /// already proved at a real voltage at or below it ('known' proofs, minus 'marginMhz'), capped at 'mhz'. So the only clock
        /// the GPU can run that was not tested is the one at the anchor itself. Empty map = no point at or below 'mv'.
        /// 'curve' must hold stock clocks in BaseMhz.
        /// 'lowered' (point editor, mV → MHz, may be null): points under the anchor the user pulled DOWN by hand. Lower
        /// only: an entry never raises a point, and it also caps every point under it, so the curve never goes down
        /// with rising voltage. Entries at or above the anchor are ignored (the flat clock is set in the main window).
        /// </summary>
        public static Dictionary<int, int> Flatten(List<CurvePoint> curve, int mv, int mhz, List<ScanPoint> known, int marginMhz, IDictionary<int, int> lowered = null)
        {
            var d = new Dictionary<int, int>();
            CurvePoint anchor = Anchor(curve, mv);
            if (anchor == null) return d;
            foreach (CurvePoint p in curve)
            {
                int target = mhz;
                if (p.VoltageMv < anchor.VoltageMv)
                {
                    int good = p.BaseMhz;
                    int proven = ProvenAt(known, p.VoltageMv);
                    if (proven > 0) good = Math.Max(good, proven - marginMhz);
                    target = Math.Min(mhz, good);
                    if (lowered != null)
                        foreach (KeyValuePair<int, int> e in lowered)
                            if (e.Key >= p.VoltageMv && e.Key < anchor.VoltageMv && e.Value > 0) target = Math.Min(target, e.Value);
                }
                d[p.Slot] = target - p.BaseMhz;
            }
            return d;
        }

        /// <summary>
        /// Clamps offsets into the driver's range (rmin &lt; 0 &lt; rmax; else nothing to do). A clamped point only ends up
        /// at or below its own stock clock, never above. True when a point stayed ABOVE the flat clock because its
        /// offset stopped at rmin: the curve then needs a GPU clock cap at the flat clock (Nvml.LockMaxClock).
        /// </summary>
        public static bool Clamp(Dictionary<int, int> d, int rmin, int rmax)
        {
            if (rmin >= 0 || rmax <= 0) return false;
            bool needCap = false;
            foreach (int k in d.Keys.ToList())
            {
                if (d[k] < rmin) { d[k] = rmin; needCap = true; }
                else if (d[k] > rmax) d[k] = rmax;
            }
            return needCap;
        }

        /// <summary>
        /// After Clamp: true when a point really stays above the flat clock (only those need the GPU clock cap). A point
        /// under the anchor that Clamp stopped at rmin (a hand-lowered point after the stock clocks drift) sits at or
        /// below its own stock clock and under the flat clock: no cap, so a card that refuses clock locks still applies.
        /// </summary>
        public static bool AboveFlat(List<CurvePoint> curve, Dictionary<int, int> d, int mhz)
        {
            foreach (CurvePoint p in curve) { int o; if (d.TryGetValue(p.Slot, out o) && p.BaseMhz + o > mhz) return true; }
            return false;
        }
    }

    /// <summary>
    /// Write-ahead scan journal (scan-journal.txt in the lab folder): "TEST mv mhz" is written and flushed BEFORE a step
    /// runs, the result (PASS / FAIL / LIMIT, or STOP / PAUSE when the step did not finish) after. If the PC froze or the
    /// driver took the app down, the last line is a TEST with no result: on the next start that step counts as a failure
    /// and the scan continues from there instead of starting over. A dry run keeps its own file.
    /// </summary>
    internal sealed class Journal
    {
        public readonly string Path;
        private readonly object _gate = new object();
        public Journal(string dir, bool dryRun) { Path = System.IO.Path.Combine(dir, dryRun ? "scan-journal-dry.txt" : "scan-journal.txt"); }

        public void Write(string kind, int mv, int mhz, string note)
        {
            string line = string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss} {1} {2} {3} {4}", DateTime.Now, kind, mv, mhz, note ?? "");
            byte[] b = Encoding.UTF8.GetBytes(line.TrimEnd() + "\r\n");
            lock (_gate) JournalFile.Append(Path, b);
        }

        /// <summary>
        /// Replays the journal into the plan. If the last run died mid-step and 'resolveCrash' is set (nobody is scanning
        /// right now), that step is written down as failed and a message is returned.
        /// </summary>
        public string Replay(List<ScanPoint> plan, bool resolveCrash)
        {
            if (!File.Exists(Path)) return null;
            string[] lines = JournalFile.ReadCompleteLines(Path);
            string pendingKind = null; int pmv = 0, pmhz = 0;
            foreach (string raw in lines)
            {
                string[] f = raw.Split(' ');
                if (f.Length < 5) continue;
                string kind = f[2]; int mv, mhz, live = 0;
                if (!Inv.TryInt(f[3], out mv) || !Inv.TryInt(f[4], out mhz)) continue;
                if (kind == "RESET") { foreach (ScanPoint q in plan) q.Clear(); pendingKind = null; continue; }
                if (kind == "WARMUP") continue;   // written inside a step when the loads reopen: the step is still open
                // The voltage the step really ran at becomes a proof's voltage: only a plausible one counts (audit F-01).
                if (f.Length >= 7 && f[5] == "live" && (!Inv.TryInt(f[6], out live) || live < MinLiveMv || live > MaxLiveMv)) live = 0;
                int ran = 0;   // "live 735 mV 1785 MHz 99%"
                if (kind == "PASS" && f.Length >= 10 && f[5] == "live" && f[9] == "MHz" && !Inv.TryInt(f[8], out ran)) ran = 0;
                if (kind == "LIMIT") live = RanHigher(f, mv);
                if (kind == "TEST" || kind == "CONFIRM" || kind == "COLD" || kind == "RUN") { pendingKind = kind; pmv = mv; pmhz = mhz; } else pendingKind = null;
                ScanPoint sp = plan.FirstOrDefault(p => p.VoltageMv == mv);
                if (sp != null) Search.Apply(sp, kind, mhz, live, ran);
                if (sp != null && kind == "PASS" && sp.ConfirmedMhz == mhz) sp.LoadShare = Share(f);
            }
            if (pendingKind == null || !resolveCrash) return null;
            Write("FAIL", pmv, pmhz, "crash/freeze/driver reset during this step (found on restart)");
            ScanPoint hit = plan.FirstOrDefault(p => p.VoltageMv == pmv);
            if (hit != null) Search.Apply(hit, "FAIL", pmhz, 0);
            return string.Format(pendingKind == "RUN"
                ? "The last scan stopped while the finished curve of {0} MHz at {1} mV ran (crash or freeze). That clock counts as unstable; Continue searches that voltage again below it."
                : pendingKind == "COLD"
                ? "The last scan stopped during the cold check of {0} MHz at {1} mV (crash or freeze). That clock counts as unstable; Continue searches that voltage again below it."
                : "The last scan stopped while testing {0} MHz at {1} mV (crash or freeze). That step counts as unstable; Continue picks up from there.", pmhz, pmv);
        }

        /// <summary>A PASS line's "... 98 W light 10%" as a LoadFill share (light = under 0), 0 = not given.</summary>
        private static double Share(string[] f)
        {
            int n = f.Length, pct;
            if (n < 2 || (f[n - 2] != "light" && f[n - 2] != "heavy") || !Inv.TryInt(f[n - 1].TrimEnd('%'), out pct) || pct < 0 || pct > 100) return 0;
            return (f[n - 2] == "light" ? -pct : pct) / 100.0;
        }

        /// <summary>X of a LIMIT line's "GPU ran at X mV instead of Y mV", 0 = another limit.</summary>
        private static int RanHigher(string[] f, int mv)
        {
            int v;
            return f.Length > 10 && f[5] == "GPU" && f[6] == "ran" && f[7] == "at" && f[10] == "instead" && Inv.TryInt(f[8], out v) && v > mv && v <= MaxLiveMv ? v : 0;
        }

        public bool HasEntries { get { return File.Exists(Path) && new FileInfo(Path).Length > 0; } }

        public Dictionary<string, GameClocks> Games() { return GameClocks.Read(File.Exists(Path) ? JournalFile.ReadCompleteLines(Path) : new string[0]); }

        /// <summary>
        /// The journal line of a step that was started and never got a result ("… TEST 885 2730"), or null. Reads the
        /// lines the way Replay does, needs no plan and writes nothing: the startup / wake reapply asks it whether a scan
        /// died with its clock still on the GPU (audit FB-03).
        /// </summary>
        public string OpenStep()
        {
            if (!File.Exists(Path)) return null;
            string open = null;
            foreach (string raw in JournalFile.ReadCompleteLines(Path))
            {
                string[] f = raw.Split(' ');
                if (f.Length < 5) continue;
                int mv, mhz;
                if (!Inv.TryInt(f[3], out mv) || !Inv.TryInt(f[4], out mhz)) continue;
                string kind = f[2];
                if (kind == "RESET") { open = null; continue; }
                if (kind == "WARMUP") continue;
                open = kind == "TEST" || kind == "CONFIRM" || kind == "COLD" || kind == "RUN" ? raw : null;
            }
            return open;
        }

        /// <summary>Range a "live" voltage must be in to be used (any RTX core voltage is well inside it).</summary>
        public const int MinLiveMv = 400, MaxLiveMv = 1500;
    }

    /// <summary>
    /// The journals' file access (scan and memory). Every entry ends in a line break and is flushed before the step runs, so
    /// a last line without one was cut off by a crash mid-write: it counts for nothing (a cut "PASS 850 2700 live 885" must
    /// not become "live 8", a cut "TEST 850 2700" not a FAIL at 27 MHz) (audit F-01). Reading ignores it; the next entry
    /// first moves it to "&lt;journal&gt;.cut.txt" (kept, never deleted), so it can't turn into a whole line later.
    /// </summary>
    internal static class JournalFile
    {
        public static string[] ReadCompleteLines(string path)
        {
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                text = sr.ReadToEnd();
            int end = text.LastIndexOf('\n');
            text = end < 0 ? "" : text.Substring(0, end + 1);
            return text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static void Append(string path, byte[] entry)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Another program (antivirus, backup, a second lab window) may have the file open for a moment.
                    using (var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
                    {
                        if (fs.Length > 0)
                        {
                            fs.Seek(-1, SeekOrigin.End);
                            if (fs.ReadByte() != '\n') SetCutAside(fs, path);
                        }
                        fs.Seek(0, SeekOrigin.End);
                        fs.Write(entry, 0, entry.Length);
                        fs.Flush(true);   // through the OS cache: must survive a hard freeze
                    }
                    return;
                }
                catch (IOException) { if (attempt >= 20) throw; Thread.Sleep(100); }
            }
        }

        /// <summary>Moves the cut-off last line out of the journal into "&lt;journal&gt;.cut.txt" and ends the journal at the
        /// last whole line.</summary>
        private static void SetCutAside(FileStream fs, string path)
        {
            int tail = (int)Math.Min(fs.Length, 64 * 1024);
            byte[] buf = new byte[tail];
            fs.Seek(fs.Length - tail, SeekOrigin.Begin);
            int got = 0; while (got < tail) { int r = fs.Read(buf, got, tail - got); if (r <= 0) break; got += r; }
            int nl = Array.LastIndexOf(buf, (byte)'\n', got - 1);
            if (nl < 0 && tail < fs.Length) { fs.Seek(0, SeekOrigin.End); fs.Write(new byte[] { 13, 10 }, 0, 2); return; }   // no line break in the last 64 KB: not a cut line, just keep entries apart
            long keep = fs.Length - tail + nl + 1;
            byte[] cut = new byte[got - (nl + 1)];
            Array.Copy(buf, nl + 1, cut, 0, cut.Length);
            using (var side = new FileStream(path + ".cut.txt", FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                byte[] head = Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss} cut off at the end of the journal: ", DateTime.Now));
                side.Write(head, 0, head.Length); side.Write(cut, 0, cut.Length); side.Write(new byte[] { 13, 10 }, 0, 2);
                side.Flush(true);
            }
            fs.SetLength(keep);
        }
    }

    /// <summary>Whole numbers in the lab's files and arguments: always written with the invariant culture, so always read
    /// with it too (a "−" minus sign on some locales broke "-1") (audit F-15).</summary>
    internal static class Inv
    {
        public static bool TryInt(string s, out int v) { return int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out v); }
    }

    /// <summary>
    /// A clock for durations (step timers, stall checks) that a Windows time sync or a DST change can't move: a wall-clock
    /// jump used to end a step early or stretch it by an hour (audit F-04). Only for elapsed time; log lines keep DateTime.Now.
    /// </summary>
    internal static class Mono
    {
        private static readonly DateTime T0 = DateTime.Now;
        private static readonly System.Diagnostics.Stopwatch Sw = System.Diagnostics.Stopwatch.StartNew();
        public static DateTime Now { get { return T0 + Sw.Elapsed; } }
    }

    /// <summary>
    /// Keeps Windows from sleeping and the screen from turning off while a profile or scan runs (a sleep mid-step ends the
    /// test and the screen going off can stall the 3D load). Per calling thread; cleared by Off or when the thread ends.
    /// </summary>
    internal static class KeepAwake
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);
        private const uint Continuous = 0x80000000, System_ = 0x1, Display = 0x2;
        public static void On() { try { SetThreadExecutionState(Continuous | System_ | Display); } catch { } }
        public static void Off() { try { SetThreadExecutionState(Continuous); } catch { } }
    }
}
