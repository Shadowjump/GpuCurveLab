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
        /// <summary>Idle → light → medium → full (long, so temps and power settle like a long gaming session).</summary>
        public static List<Phase> Plan()
        {
            return new List<Phase>
            {
                new Phase { Name = "Idle",   Intensity = 0,    Seconds = 15,  SettleSeconds = 5 },
                new Phase { Name = "Light",  Intensity = 0.3,  Seconds = 45,  SettleSeconds = 20 },
                new Phase { Name = "Medium", Intensity = 0.6,  Seconds = 45,  SettleSeconds = 20 },
                new Phase { Name = "Full",   Intensity = 1.0,  Seconds = 240, SettleSeconds = 120 },
            };
        }

        public static void Summarize(Phase p)
        {
            DateTime start = p.Samples.Count > 0 ? p.Samples[0].Time : DateTime.Now;
            var tail = p.Samples.Where(s => (s.Time - start).TotalSeconds >= p.SettleSeconds).ToList();
            if (tail.Count == 0) tail = p.Samples;
            if (tail.Count == 0) return;
            p.MedMhz = Median(tail.Select(s => s.CoreMhz));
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
        public int LiveMv;                       // voltage the GPU really ran at in the best passing step
        public string Pending;                   // "TEST"/"CONFIRM" started, no result yet
        public string State = "planned";        // planned / testing / done / failed / limited
        /// <summary>Cold check (end of the scan): the clock that also ran error-free on a cool GPU, where it really reaches
        /// the full curve clock (hot, it runs up to two bins under it). 0 = not checked. ColdReached false = the GPU did
        /// not get to the clock even cool and lightly loaded (nothing untested could run, but nothing was shown either).</summary>
        public int ColdMhz; public bool ColdReached;
        /// <summary>Not reached under the old warm cool-down goal (journal COLDNA, up to 0.3.3: idle + 8 °C): due for one
        /// more cold check with the cooler goal. Not reached now is COLDNR, which is final.</summary>
        public bool ColdWarm;
        /// <summary>An extra voltage of "finer voltage steps" (between two normal ones).</summary>
        public bool InBetween;
        /// <summary>The journal holds something for this voltage (a result, a proof or an open step).</summary>
        public bool Touched { get { return State != "planned" || PassMhz > 0 || FailMhz > 0 || LimitMhz > 0 || Proofs.Count > 0 || Pending != null; } }
        public bool Finished { get { return State == "done" || State == "failed" || State == "limited"; } }
        public bool NeedsCold { get { return State == "done" && StableMhz > 0 && (ColdMhz < StableMhz || ColdWarm); } }
        /// <summary>The voltage a result really holds for: the planned one, or the higher one the GPU ran at ("ran at X mV").</summary>
        public int ProvenMv { get { return Math.Max(VoltageMv, LiveMv); } }
        public double MhzPerMv { get { return StableMhz > 0 && VoltageMv > 0 ? (double)StableMhz / VoltageMv : 0; } }
        public void Clear() { PassMhz = FailMhz = LimitMhz = ConfirmedMhz = StableMhz = LiveMv = StartedMhz = ColdMhz = 0; ColdReached = ColdWarm = false; Pending = StartedKind = null; lock (Proofs) Proofs.Clear(); State = "planned"; }
    }

    /// <summary>A clock that survived the long confirm run, at the voltage the GPU really ran it.</summary>
    internal struct Proof { public int Mv, Mhz; }

    internal struct NextStep
    {
        public string Kind;   // TEST / CONFIRM (run it), DONE / SKIP (write it, point is finished)
        public int Mhz; public string Note;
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
        public const int DefaultBelowUsualMv = 200, MinBelowUsualMv = 25, MaxBelowUsualMv = 200, PlanStepMv = 25;
        // Safety margin (user setting): applied clocks sit this far under what the scan proved, in whole clock bins.
        public const int DefaultMarginMhz = 15, MaxMarginMhz = 105;
        public static int ClampMargin(int mhz) { return Math.Max(DefaultMarginMhz, Math.Min(MaxMarginMhz, (int)Math.Round(mhz / 15.0) * 15)); }

        public static int Bin(int mhz) { return (int)Math.Round(mhz / (double)FineMhz) * FineMhz; }
        private static int MinNz(int a, int b) { return a == 0 ? b : b == 0 ? a : Math.Min(a, b); }

        /// <param name="hint">stable clock of the voltage below (clocks only rise with voltage), 0 = none</param>
        /// <param name="maxAboveStock">highest offset worth trying / the driver allows</param>
        /// <param name="minMhz">lowest flat clock the driver's offset range can express, 0 = unknown</param>
        public static NextStep Next(ScanPoint sp, int hint, int maxAboveStock, int minMhz)
        {
            int lo = sp.PassMhz, hi = MinNz(sp.FailMhz, sp.LimitMhz);
            int floor = Math.Max(sp.StockMhz - MaxBelowStockMhz, minMhz);
            int ceil = sp.StockMhz + maxAboveStock;
            // Results above the ceiling (older journals, or a lower ceiling now) are ignored: a pass up there still
            // proves the ceiling, a fail up there says nothing about it.
            if (lo > ceil) lo = (ceil / FineMhz) * FineMhz;
            if (hi > ceil) hi = 0;
            if (lo == 0)
            {
                int f = hi == 0 ? Bin(Math.Max(sp.StockMhz, hint)) : Bin(hi - CoarseMhz);
                if (hi == 0 && f > ceil) f = Bin(ceil - FineMhz);
                if (hi != 0 && f >= hi) f = hi - FineMhz;
                if (f < floor)
                    return sp.FailMhz == 0 && sp.LimitMhz != 0 ? Make("SKIP", 0, "could not be reached (power or heat limit)")
                                                               : Make("DONE", 0, "unstable even well below stock");
                return Make("TEST", f, "");
            }
            // Done once the next step has no room (ceiling or a known fail right above); the best pass gets a long confirm first.
            NextStep end = sp.ConfirmedMhz == lo ? Make("DONE", lo, "confirmed") : Make("CONFIRM", lo, "");
            int above = lo - sp.StockMhz;
            int step = above >= CarefulAboveStockMhz ? FineMhz : above >= SlowAboveStockMhz ? SlowStepMhz : CoarseMhz;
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

        public static void Apply(ScanPoint sp, string kind, int mhz, int liveMv)
        {
            switch (kind)
            {
                case "TEST":
                case "CONFIRM":
                    sp.Pending = kind; sp.StartedKind = kind; sp.StartedMhz = mhz; if (!sp.Finished) sp.State = "testing"; break;
                case "COLD":
                    // a cold-check burst started (end of the scan): open like a TEST, so a crash in it counts as a FAIL
                    sp.Pending = kind; break;
                case "COLDOK":
                case "COLDNA":
                case "COLDNR":
                    if (sp.Pending == "COLD" || sp.Pending == null) { sp.ColdMhz = mhz; sp.ColdReached = kind == "COLDOK"; sp.ColdWarm = kind == "COLDNA"; }
                    sp.Pending = null; break;
                case "PASS":
                    if (mhz >= sp.PassMhz) { sp.PassMhz = mhz; if (liveMv > 0) sp.LiveMv = liveMv; }
                    // A confirm can be at a clock below the best short pass (capped by the ceiling): it becomes the pass.
                    // After a PAUSE the repeated step's own CONFIRM line can be missing from the journal (seen once):
                    // the pass still belongs to the confirm that was started for this clock.
                    if (sp.Pending == "CONFIRM" || (sp.Pending == null && sp.StartedKind == "CONFIRM" && sp.StartedMhz == mhz))
                    {
                        sp.PassMhz = mhz; sp.ConfirmedMhz = mhz; if (liveMv > 0) sp.LiveMv = liveMv;
                        lock (sp.Proofs) sp.Proofs.Add(new Proof { Mv = liveMv > 0 ? liveMv : sp.VoltageMv, Mhz = mhz });
                    }
                    sp.Pending = sp.StartedKind = null; break;
                case "FAIL":
                    // A cold check failing on a finished point: it was only stable hot. The point is searched again
                    // below that clock (the fail is the new upper bound) and cold-checked again.
                    if (sp.Pending == "COLD") { sp.State = "testing"; sp.StableMhz = 0; sp.ColdMhz = 0; sp.ColdReached = sp.ColdWarm = false; }
                    sp.FailMhz = MinNz(sp.FailMhz, mhz);
                    Drop(sp, mhz);   // a pass at or above an unstable clock no longer counts
                    lock (sp.Proofs) sp.Proofs.RemoveAll(p => p.Mhz >= mhz);
                    sp.Pending = sp.StartedKind = null; break;
                case "LIMIT":
                    sp.LimitMhz = MinNz(sp.LimitMhz, mhz);
                    Drop(sp, mhz);   // a ceiling, not instability: earlier 2-minute proofs stay
                    sp.Pending = sp.StartedKind = null; break;
                case "DONE":
                    sp.StableMhz = mhz; sp.State = mhz > 0 ? "done" : "failed"; sp.Pending = null; break;
                case "SKIP":
                    sp.StableMhz = 0; sp.State = "limited"; sp.Pending = null; break;
                default:   // STOP / PAUSE: the step did not finish and says nothing about stability
                    sp.Pending = null; if (kind != "PAUSE") sp.StartedKind = null; break;
            }
        }
    }

    /// <summary>One scan at a time on this PC. Other tuning tools can test this mutex to stay off the GPU while a scan runs.</summary>
    internal static class ScanLock
    {
        public const string Name = @"Global\GpuCurveLab.Scan";

        /// <summary>True while another thread or process is scanning: its last journal line is a running step, not a crash.</summary>
        public static bool HeldElsewhere()
        {
            try
            {
                using (var m = new Mutex(false, Name))
                {
                    bool got;
                    try { got = m.WaitOne(0); } catch (AbandonedMutexException) { got = true; }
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
    /// under a power limit it then clocks higher). So the scan tests voltages from 200 mV (a setting, 200 at most) below the usual full-load
    /// voltage up to it, finds the highest stable clock at each, and recommends:
    ///  - "Same speed, less power": the lowest voltage whose stable clock reaches the usual full-load clock.
    ///  - "Best efficiency": the tested point with the most MHz per mV (the knee of the stable curve).
    /// </summary>
    internal static class Smart
    {
        /// <param name="fine">finer voltage steps (user setting, off by default): one more voltage halfway between each pair of
        /// the normal ones. The normal ones stay exactly the same, so switching it on or off never loses a result (the
        /// journal is keyed by voltage; switching off only hides the in-between rows).</param>
        public static List<ScanPoint> PlanScan(List<CurvePoint> curve, int typicalMv, int belowMv, bool fine = false)
        {
            var plan = new List<ScanPoint>();
            if (curve == null || curve.Count == 0) return plan;
            if (typicalMv <= 0) return plan;   // not profiled: the plan is built around the voltage THIS GPU really runs at, never a guess
            int lo = typicalMv - Math.Max(Search.MinBelowUsualMv, belowMv);
            int last = -100;
            foreach (CurvePoint p in curve)
            {
                if (p.VoltageMv < lo || p.VoltageMv > typicalMv + 5) continue;
                if (p.VoltageMv - last < Search.PlanStepMv) continue;
                plan.Add(new ScanPoint { Slot = p.Slot, VoltageMv = p.VoltageMv, StockMhz = p.BaseMhz });
                last = p.VoltageMv;
            }
            if (!fine) return plan;
            var all = new List<ScanPoint>();
            for (int i = 0; i < plan.Count; i++)
            {
                all.Add(plan[i]);
                if (i + 1 == plan.Count) break;
                int a = plan[i].VoltageMv, b = plan[i + 1].VoltageMv, mid2 = a + b;   // 2 × the midpoint: no rounding
                // the real curve point closest to halfway (points sit 5–10 mV apart); ties go to the lower voltage
                CurvePoint m = curve.Where(p => p.VoltageMv > a && p.VoltageMv < b && all.All(q => q.VoltageMv != p.VoltageMv))
                                    .OrderBy(p => Math.Abs(2 * p.VoltageMv - mid2)).ThenBy(p => p.VoltageMv).FirstOrDefault();
                if (m != null) all.Add(new ScanPoint { Slot = m.Slot, VoltageMv = m.VoltageMv, StockMhz = m.BaseMhz, InBetween = true });
            }
            return all;
        }

        /// <summary>
        /// The plan everyone uses: built WITH the in-between voltages and replayed from the journal, then, with finer steps
        /// off, the in-between rows that hold nothing are dropped. So the setting decides what is scanned and listed, never
        /// what is proven: a clock proven at an in-between voltage stays usable (Apply, reapply, picks) after switching off.
        /// </summary>
        public static List<ScanPoint> Visible(List<ScanPoint> replayedFullPlan, bool fine)
        {
            return fine ? replayedFullPlan : replayedFullPlan.Where(p => !p.InBetween || p.Touched).ToList();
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
        /// Your usual clock at the lowest voltage whose confirmed clock is at least that. No extra margin: the clock is the
        /// usual one, already at or under what that voltage passed (seen in testing: 885 mV passed 2730, usual 2722, and the
        /// margin had pushed the pick up to 935 mV). Only a safety margin set ABOVE the default one asks for more: the
        /// voltage must have passed the usual clock plus the extra (margin 30 → usual + 15).
        /// </summary>
        public static Pick SameSpeed(List<ScanPoint> pts, int typicalMhz, int marginMhz)
        {
            if (typicalMhz <= 0) return null;   // "same speed" means nothing before the GPU was profiled
            int extra = Math.Max(0, marginMhz - Search.DefaultMarginMhz);
            Pick c = Candidates(pts, 0).FirstOrDefault(p => p.ProvenMhz >= typicalMhz + extra);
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

        /// <summary>Rough power of (mhz @ mv) against the usual full load, as a fraction (0.8 = 20 % less). 0 = unknown.</summary>
        public static double PowerVs(int mv, int mhz, int typicalMv, int typicalMhz)
        {
            if (typicalMv <= 0 || typicalMhz <= 0) return 0;
            return ((double)mv * mv * mhz) / ((double)typicalMv * typicalMv * typicalMhz);
        }

        /// <summary>Reopens finished points that have room left under a (raised) ceiling. Returns how many.</summary>
        public static int Reopen(List<ScanPoint> pts, int maxAboveStock)
        {
            int n = 0;
            foreach (ScanPoint p in pts)
                if (p.State == "done" && p.PassMhz > 0 && Search.Next(p, 0, maxAboveStock, 0).Kind == "TEST")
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
                if (kind == "TEST" || kind == "CONFIRM" || kind == "COLD") { pendingKind = kind; pmv = mv; pmhz = mhz; } else pendingKind = null;
                ScanPoint sp = plan.FirstOrDefault(p => p.VoltageMv == mv);
                if (sp != null) Search.Apply(sp, kind, mhz, live);
            }
            if (pendingKind == null || !resolveCrash) return null;
            Write("FAIL", pmv, pmhz, "crash/freeze/driver reset during this step (found on restart)");
            ScanPoint hit = plan.FirstOrDefault(p => p.VoltageMv == pmv);
            if (hit != null) Search.Apply(hit, "FAIL", pmhz, 0);
            return string.Format(pendingKind == "COLD"
                ? "The last scan stopped during the cold check of {0} MHz at {1} mV (crash or freeze). That clock counts as unstable; Continue searches that voltage again below it."
                : "The last scan stopped while testing {0} MHz at {1} mV (crash or freeze). That step counts as unstable; Continue picks up from there.", pmhz, pmv);
        }

        public bool HasEntries { get { return File.Exists(Path) && new FileInfo(Path).Length > 0; } }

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
                open = kind == "TEST" || kind == "CONFIRM" || kind == "COLD" ? raw : null;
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
