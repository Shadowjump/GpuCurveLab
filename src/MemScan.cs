using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GpuLab
{
    /// <summary>The memory scan's options (Memory window, Options…). The defaults are what the scan always did.</summary>
    internal sealed class MemTuning
    {
        public int StartMhz = 200;                 // the first offset tested
        public int MaxMhz;                         // highest offset tested, 0 = the driver's maximum
        public int CoarseMhz = 200, FineMhz = 50;  // the climb's step; the smallest step near the limit
        public int MarginMhz = 50;                 // what Apply sets sits this far under the confirmed best
        public int CoarseSeconds = 30, StepSeconds = 60, ConfirmSeconds = 300;

        /// <summary>Into the allowed ranges. Steps can only be made smaller and tests only longer than the defaults: a bigger
        /// jump is more likely to hang the PC, a shorter test misses more.</summary>
        public MemTuning Clamp()
        {
            Func<int, int, int, int, int> fit = (v, lo, hi, grid) => Math.Max(lo, Math.Min(hi, (int)Math.Round(v / (double)grid) * grid));
            CoarseMhz = fit(CoarseMhz, 50, 200, 25); FineMhz = fit(FineMhz, 25, 50, 25);
            StartMhz = fit(StartMhz, 25, 1000, 25); MarginMhz = fit(MarginMhz, 50, 300, 25);
            MaxMhz = MaxMhz <= 0 ? 0 : fit(MaxMhz, 25, 6000, 25);
            CoarseSeconds = fit(CoarseSeconds, 30, 300, 1); StepSeconds = fit(StepSeconds, 60, 600, 1); ConfirmSeconds = fit(ConfirmSeconds, 300, 3600, 1);
            return this;
        }

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture, "start=+{0} max={1} coarse={2} fine={3} margin={4} climb={5}s near-limit={6}s confirm={7}s",
                StartMhz, MaxMhz > 0 ? "+" + MaxMhz : "driver", CoarseMhz, FineMhz, MarginMhz, CoarseSeconds, StepSeconds, ConfirmSeconds);
        }
    }

    /// <summary>What one memory step really did, from the note of its journal line. 0 / null = not written down (journals
    /// before 0.3.8).</summary>
    internal sealed class MemDetail
    {
        public int Seconds, Checks, VramMb, MaxC, MaxMemC, Switches;
        public string Bandwidth;                   // "197.9-198.5": lowest and highest reading
        public string Why;                         // FAIL / SLOW / LIMIT: the reason in words

        /// <summary>"14 checks of 2.5 GB in 30 s, 197.9-198.5 GB/s, GPU max 61 °C", "" = nothing known.</summary>
        public string Text()
        {
            var p = new List<string>();
            if (Checks > 0) p.Add(Checks + (Checks == 1 ? " check" : " checks") + (VramMb > 0 ? string.Format(CultureInfo.InvariantCulture, " of {0:0.0} GB", VramMb / 1024.0) : "") + (Seconds > 0 ? " in " + MemScan.Duration(Seconds) : ""));
            if (Switches > 0) p.Add(Switches + " clock switches");
            if (Bandwidth != null) p.Add(Bandwidth + " GB/s");
            if (MaxC > 0) p.Add("GPU max " + MaxC + " °C");
            if (MaxMemC > 0) p.Add("memory max " + MaxMemC + " °C");
            return string.Join(", ", p.ToArray());
        }
    }

    /// <summary>What the memory scan knows. Rebuilt from mem-journal.txt, the same way the core scan's plan is.</summary>
    internal sealed class MemState
    {
        public double BaseGbps;                  // bandwidth at stock (0 = not measured yet)
        public double MedianBase;                // stock as the earlier steps were compared with it, while that was a median (MemJournal.P90)
        public int PassMhz;                      // highest offset with no errors (0 = stock only)
        public int FailMhz;                      // lowest offset with errors / a crash (0 = none yet)
        public int SlowMhz;                      // lowest offset where bandwidth went DOWN (the memory repeating bad transfers)
        public int LimitMhz;                     // lowest offset the GPU did not really run (driver / power), 0 = none
        public int ConfirmedMhz;                 // offset that also survived the long run
        public readonly SortedDictionary<int, double> Gbps = new SortedDictionary<int, double>();   // offset → bandwidth of its pass
        public readonly SortedDictionary<int, string> Result = new SortedDictionary<int, string>(); // offset → pass / errors / slower / ...
        public readonly SortedDictionary<int, double> Watts = new SortedDictionary<int, double>();  // offset → board power during it (0 = stock)
        /// <summary>Bandwidth of the passes since the last BASE (each start / Continue measures stock again): same
        /// temperature and clocks, so these compare tightly (0.02 % apart at one clock), unlike other days' (~2.4 %).</summary>
        public readonly SortedDictionary<int, double> SessionGbps = new SortedDictionary<int, double>();
        /// <summary>offset → what its last finished step did (checks, VRAM, temperature, reason). For the window only: no
        /// decision reads it.</summary>
        public readonly SortedDictionary<int, MemDetail> Detail = new SortedDictionary<int, MemDetail>();
        public string Pending;                   // TEST / CONFIRM started, no result yet
        public int PendingMhz;
        public bool Done;
        /// <summary>An offset that read slower than a lower one (journal MAYBE) and is measured again before that counts: the
        /// lower offset it fell under (0 = stock), that one's new speed (0 = not measured again yet), how often in a row it read
        /// slower, and whether it was the confirm run that did. SuspectMhz 0 = none.</summary>
        public int SuspectMhz, SuspectRef, SuspectTries; public double SuspectRefGbps; public bool SuspectConfirm;
        public void NoSuspect() { SuspectMhz = SuspectRef = SuspectTries = 0; SuspectRefGbps = 0; SuspectConfirm = false; }
        /// <summary>A confirm run without errors whose speed sagged by its last minute (MemScan.Sagged): the offset, how many runs
        /// in a row did that, and whether stock must be measured next, while the GPU is still as warm. 0 = none.</summary>
        public int SagMhz, SagTries; public bool SagRef;
        public void NoSag() { SagMhz = SagTries = 0; SagRef = false; }
        /// <summary>The user's maximum offset (0 = none): an earlier pass above it is not the best and is not confirmed. A
        /// setting, not a result: Clear leaves it.</summary>
        public int CapMhz;

        public void Clear()
        {
            BaseGbps = MedianBase = 0; PassMhz = FailMhz = SlowMhz = LimitMhz = ConfirmedMhz = 0; Gbps.Clear(); Result.Clear(); Watts.Clear(); SessionGbps.Clear(); Detail.Clear(); Pending = null; PendingMhz = 0; Done = false; NoSuspect(); NoSag();
        }

        /// <summary>The upper bound: nothing at or above it is worth testing.</summary>
        public int Ceiling(int driverMax)
        {
            int c = driverMax;
            foreach (int x in new[] { FailMhz, SlowMhz, LimitMhz }) if (x > 0 && x <= c) c = x - 1;
            return c;
        }

        /// <summary>What Apply may set: 0 until the best offset passed the long confirm run; then one safety step under it, or
        /// 'chosen' (a passed row at or under it). Only call this "too close to stock" when Confirmed() is true: an
        /// unconfirmed best gives 0 as well, and the window used to tell people to stay at stock (issue 3).</summary>
        public int Pick(int chosen, int marginMhz)
        {
            int best = Best();
            if (!Confirmed()) return 0;
            string r;
            if (chosen > 0 && chosen <= best && Result.TryGetValue(chosen, out r) && r == "pass") return chosen;
            return Math.Max(0, best - marginMhz);
        }

        /// <summary>The best offset passed the long confirm run, not just its short test.</summary>
        public bool Confirmed() { int b = Best(); return b > 0 && ConfirmedMhz == b; }

        /// <summary>
        /// The sweet spot: the lowest passing offset within 0.5 % of the best bandwidth seen (measurements repeat to ~0.1 %). Past it the memory may still pass
        /// but gives (almost) nothing more, and on GDDR6X / GDDR7 it is getting closer to the point where it slows down.
        /// 0 = none (stock is best or nothing passed).
        /// </summary>
        public int Best()
        {
            var ok = Gbps.Where(kv => kv.Key > 0 && kv.Key <= PassMhz && (CapMhz <= 0 || kv.Key <= CapMhz) && (FailMhz == 0 || kv.Key < FailMhz) && Result.ContainsKey(kv.Key) && Result[kv.Key] == "pass").ToList();
            if (ok.Count == 0) return 0;
            double top = ok.Max(kv => kv.Value);
            if (BaseGbps > 0 && top <= BaseGbps * 1.005) return 0;   // faster memory, no more speed: not worth it
            return ok.Where(kv => kv.Value >= top * 0.995).Min(kv => kv.Key);
        }
    }

    /// <summary>
    /// The memory overclock scan. With the core curve at stock (so a wrong result can only be the memory), it raises the
    /// memory clock offset step by step; each step runs the VRAM test (VramTest): 30 s while climbing with nothing found
    /// above yet, a minute once a FAIL / SLOW / LIMIT bounds it (the steps near the edge). A step:
    ///   FAIL   any wrong word, a CUDA / driver error, or a crash (found in the journal on the next start)
    ///   SLOW   no errors, but bandwidth 0.5 % under a lower offset's of the same session (SlowAgainst; TEST and
    ///          CONFIRM), and again each time both were measured once more, one right after the other (MAYBE, REF): the memory is
    ///          already repeating bad transfers (GDDR6X / GDDR7 error correction). Treated as the top: going higher only gets worse.
    ///   SAG    a confirm without errors that was over 5 % slower in its last minute than in its first 30 s: stock is measured
    ///          while the GPU is still warm (slower too = heat or another program, the scan stops and counts nothing), then the
    ///          confirm runs once more; a second sag is SLOW. Never CONFIRMED.
    ///   LIMIT  the GPU never ran the memory at that clock (driver / power): a ceiling, not instability
    ///   PASS   no errors, ran the clock; its bandwidth is kept
    /// Coarse steps up to the first FAIL / SLOW, then halving down to 50 MHz, then the sweet spot (MemState.Best) gets a
    /// 5-minute confirm, which also switches the memory clock down and up while it holds test data. The offset is always back at 0 when the scan ends; a crash mid-step counts as a FAIL.
    /// </summary>
    internal sealed class MemScan
    {
        /// <summary>Steps, limits and test lengths (the user's options).</summary>
        public MemTuning Tuning = new MemTuning();
        // Coarse climb steps are shorter: far under the edge a clock passes or fails in seconds, and whatever is applied
        // has passed the 5-minute confirm anyway. Near the edge (bisection, look-above) steps keep the full minute.
        public int StepSeconds = 60, CoarseSeconds = 30, ConfirmSeconds = ConfirmRealSeconds, BaseSeconds = 30;
        public const int ConfirmRealSeconds = 300;
        /// <summary>How long the confirm run lasts (a dry run uses short steps).</summary>
        public static int ConfirmFor(bool dry) { return dry ? DryConfirmSeconds : ConfirmRealSeconds; }
        public const int DryStepSeconds = 4, DryCoarseSeconds = 3, DryConfirmSeconds = 8, DryBaseSeconds = 3;
        public static string Duration(int seconds) { return seconds >= 60 && seconds % 60 == 0 ? (seconds / 60) + " min" : seconds + " s"; }
        public bool DryRun = Array.IndexOf(Environment.GetCommandLineArgs(), "--dryscan") > 0;
        /// <summary>The usual full-load core clock (0 = from the stock curve). The test pins the core a bit under it.</summary>
        public int CoreMaxMhz;
        private int _corePin, _baseCore;
        private double _baseMedian;   // stock speed of this run as a median, to compare a sagging confirm's stock check with
        public event Action<string> Status;
        public event Action Changed;

        public readonly MemState State = new MemState();
        public volatile string Step = "";        // what runs now, for the window
        public DateTime StepEnds;
        public volatile int StepMhz;
        public double LiveGbps; public volatile int LiveMemMhz, LiveMemC, LiveChecks, LiveVramMb;
        /// <summary>Memory junction temperature that pauses the scan (GDDR6X throttles itself near 110 °C), on cards that report it.</summary>
        public const int MemPauseC = 100;

        private readonly MemJournal _journal;
        private int _driverMax, _baseMhz;
        // Some drivers run compute work (this test) in P2, with the memory under its full speed even when pinned: RTX 5080,
        // driver 621.24: 14801, not 15001 MHz, and every offset counts from there (+200 ran 15001). Until 0.3.7 each step was
        // then called "not reached". A game runs at full speed + offset, so the test must too: this gap is added to every offset.
        private int _gap, _userMax, _driverTop; private bool _gapTried;
        internal const int MaxGapMhz = 600;

        /// <summary>How far under full speed the memory runs during the test, 0 = not, or too far to make up (5070 Ti laptop's
        /// P2: 11001 of 14001 MHz, where an offset does nothing).</summary>
        internal static int GapOf(int fullMhz, int ranMhz) { int g = fullMhz - ranMhz; return ranMhz > 0 && g > 25 && g <= MaxGapMhz ? g : 0; }

        private void SetGap(int gap) { _gap = gap; _driverMax = Math.Min(_userMax, _driverTop - gap); }
        private Thread _thread;
        private volatile bool _stop, _running;

        public bool Running { get { return _running; } }
        /// <summary>Set when the scan could not put the memory clock back to stock at its end (why); the window follows it
        /// up (audit FB-07).</summary>
        public volatile string ResetProblem;
        public int DriverMax { get { return _driverMax; } }

        public MemScan(MemJournal journal) { _journal = journal; }

        private void Say(string s) { try { var h = Status; if (h != null) h(s); } catch { } }
        private void Changed_() { try { var h = Changed; if (h != null) h(); } catch { } }

        public void Start()
        {
            if (_running) return;
            _running = true; _stop = false;
            _thread = new Thread(Run) { IsBackground = true, Name = "MemScan" };
            _thread.Start();
        }

        public void Stop() { _stop = true; }
        public bool Join(int ms) { Thread t = _thread; return t == null || t.Join(ms); }

        /// <summary>Nothing above the highest pass has failed / slowed / not been reached yet: the coarse climb. (Shared by
        /// Next and the step length, so the two can't disagree.)</summary>
        public static bool Open(MemState s, int driverMax, out int ceil, out int lo, out int hi)
        {
            ceil = s.Ceiling(driverMax); lo = s.PassMhz;
            hi = Math.Min(ceil + 1, new[] { s.FailMhz, s.SlowMhz, s.LimitMhz }.Where(x => x > 0).DefaultIfEmpty(int.MaxValue).Min());
            return hi == int.MaxValue || hi > driverMax;
        }

        /// <summary>A step slower than this share of a lower clock's speed, measured in the same session, is SLOW. Within
        /// a session one clock repeats to ~0.02 % (5070 Ti laptop, 2026-12-16) and each +50 MHz adds ~0.3 %, so 0.5 % is
        /// far above noise. Until 0.3.2: 2 % against every session's values, where other days differ by ~2.4 %.</summary>
        public const double SlowShare = 0.995;

        /// <summary>TEST / CONFIRM: the faster lower clock (or this session's stock speed) the step fell under, else 0.
        /// Only this session's values count: comparing with another day's could call a good clock slower.</summary>
        public static double SlowAgainst(MemState s, int mhz, double med)
        {
            double below = s.SessionGbps.Where(kv => kv.Key < mhz).Select(kv => kv.Value).DefaultIfEmpty(s.BaseGbps).Max();
            if (s.BaseGbps > below) below = s.BaseGbps;
            return below > 0 && med < below * SlowShare ? below : 0;
        }

        /// <summary>One slower reading is no proof: on an RTX 5090 laptop, where one clock reads up to ~1.5 % apart, a scan ended at
        /// +1200 for 607 against 610 GB/s, a clock that had read 614 the day before. So the two clocks are measured again, one right after
        /// the other, and only this many slower readings in a row (the first included) are SLOW.</summary>
        public const int SlowReadings = 3;

        /// <summary>The verdict of a step without errors that really ran its clock: "PASS", "MAYBE" (measure both again) or
        /// "SLOW". 'against' = the speed it fell under. A clock measured again is compared with the other one's new speed only.</summary>
        public static string SpeedVerdict(MemState s, int mhz, double med, out double against)
        {
            bool again = s.SuspectMhz == mhz && mhz > 0 && s.SuspectRefGbps > 0;
            against = again ? (med < s.SuspectRefGbps * SlowShare ? s.SuspectRefGbps : 0) : SlowAgainst(s, mhz, med);
            return against <= 0 ? "PASS" : again && s.SuspectTries + 1 >= SlowReadings ? "SLOW" : "MAYBE";
        }

        /// <summary>A confirm's speed held when its last minute is within 5 % of its first 30 s (medians). The two healthy cards
        /// measured moved 0.02 % (5070 Ti laptop, another at +2800); the RTX 3050 laptop of issue 3 fell 12.6 % and was still
        /// called confirmed, because the step's own speed is its 90th percentile, i.e. its good part.</summary>
        public const double SagShare = 0.95;
        public static bool Sagged(double early, double late) { return early > 0 && late > 0 && late < early * SagShare; }

        private static double MedianOf(IEnumerable<double> v) { List<double> l = v.OrderBy(x => x).ToList(); return l.Count == 0 ? 0 : l[l.Count / 2]; }

        /// <summary>How long a step runs: BASE / CONFIRM fixed; a TEST of the open climb is short, one near the edge long, and so
        /// are the ones that settle whether a clock is slower.</summary>
        public static int SecondsFor(string kind, MemState s, int driverMax, int baseS, int coarseS, int stepS, int confirmS)
        {
            if (kind == "BASE") return baseS;
            if (kind == "CONFIRM") return confirmS;
            int c, l, h;
            if (kind == "REF") return stepS;
            lock (s) return s.SuspectMhz == 0 && Open(s, driverMax, out c, out l, out h) ? coarseS : stepS;
        }

        /// <summary>The next step, from the state alone (also tested off the GPU). Kind: BASE / TEST / REF (a
        /// lower offset once more, see MemState.SuspectMhz) / CONFIRM / DONE.</summary>
        public static KeyValuePair<string, int> Next(MemState s, int driverMax, MemTuning tune = null)
        {
            if (tune == null) tune = new MemTuning();
            int CoarseMhz = tune.CoarseMhz, FineMhz = tune.FineMhz;
            if (s.BaseGbps <= 0) return new KeyValuePair<string, int>("BASE", 0);
            if (s.SagRef) return new KeyValuePair<string, int>("REF", 0);
            if (s.SuspectMhz > 0) return s.SuspectRefGbps <= 0 ? new KeyValuePair<string, int>("REF", s.SuspectRef) : new KeyValuePair<string, int>("TEST", s.SuspectMhz);
            int ceil, lo, hi;
            bool open = Open(s, driverMax, out ceil, out lo, out hi);
            // Steps are whole FineMhz: with a driver maximum that isn't one (+1025), the climb ends at +1000, not at the
            // maximum, or it would test +1000 again and again (audit F-09).
            int top = ceil / FineMhz * FineMhz;
            if (open && lo < top) return new KeyValuePair<string, int>("TEST", Math.Min(lo == 0 ? tune.StartMhz : lo + CoarseMhz, top));
            if (!open && hi - lo > FineMhz)
            {
                int mid = (lo + (hi - lo) / 2) / FineMhz * FineMhz;
                if (mid <= lo) mid = lo + FineMhz;
                if (mid < hi) return new KeyValuePair<string, int>("TEST", mid);
            }
            int best = s.Best();
            // Coarse steps can jump over the bandwidth peak (+1400 fine, +1600 already slower): look just above the best
            // pass before confirming it.
            if (best > 0)
                foreach (int d in new[] { 2 * FineMhz, FineMhz })
                {
                    int f = best + d;
                    if (f < hi && f <= ceil && !s.Result.ContainsKey(f)) return new KeyValuePair<string, int>("TEST", f);
                }
            if (best <= 0 || s.ConfirmedMhz == best) return new KeyValuePair<string, int>("DONE", best);
            return new KeyValuePair<string, int>("CONFIRM", best);
        }

        private void Run()
        {
            Mutex gate = null; bool owned = false, locked = false, touched = false; Nvml nv = null; VramTest vt = null;
            try
            {
                KeepAwake.On();
                gate = new Mutex(false, ScanLock.Name);
                try { owned = gate.WaitOne(ScanLock.Wait); } catch (AbandonedMutexException) { owned = true; }
                if (!owned) { Say("A GPU curve lab scan is already running."); return; }
                nv = new Nvml();
                if (!nv.Ok) { Say("Can't read the GPU sensors (NVML). Nothing was changed."); return; }
                // NVML, NvAPI and CUDA each pick "GPU 0" on their own: with two cards they may be different ones (audit F-05)
                if (nv.Count > 1) { Say("This PC has " + nv.Count + " NVIDIA GPUs. The lab can only tune a PC with one. Nothing was changed."); return; }
                int cur, min;
                if (!NvCurve.MemOffset(out cur, out min, out _driverMax, out _baseMhz)) { Say("This GPU does not allow memory overclocking (" + NvCurve.LastError + "). Nothing was changed."); return; }
                _baseMhz -= cur;   // the driver reports the P0 clock with the offset in it
                int mm = Array.IndexOf(Environment.GetCommandLineArgs(), "--memmax");   // debug: test no higher than this
                int mmv; if (mm > 0 && mm + 1 < Environment.GetCommandLineArgs().Length && Inv.TryInt(Environment.GetCommandLineArgs()[mm + 1], out mmv)) _driverMax = Math.Min(_driverMax, mmv);
                _driverTop = _driverMax;
                if (Tuning.MaxMhz > 0) _driverMax = Math.Min(_driverMax, Tuning.MaxMhz);
                _userMax = _driverMax;
                lock (State) State.CapMhz = Tuning.MaxMhz;
                _lowMemMhz = nv.LowestMemClock();
                int pauseC = nv.PauseAtC(), resumeC = pauseC - 15;
                Say("Preparing: core curve and memory back to stock, taking the video memory…");
                // The core at stock: a wrong result can then only come from the memory.
                touched = true;   // from here on the curve / memory may differ from before: the window puts them back when the scan ends
                if (!DryRun && (!NvCurve.ResetToStock() || !NvCurve.SetMemOffset(0))) { Say("Can't write the GPU settings: " + NvCurve.LastError + ". Run as Administrator."); return; }
                // Under steady compute work the driver drops to P2 (slower memory, no offset): hold the core high and pin
                // the memory to P0's clock + the offset being tested, every step (see Nvml.LockMemClock).
                if (CoreMaxMhz <= 0)
                {
                    List<CurvePoint> stock = NvCurve.Read();
                    CoreMaxMhz = stock != null && stock.Count > 0 ? stock.Max(p => p.BaseMhz) * 9 / 10 : 0;
                }
                // One fixed core clock for every step: the copy speed then depends on the memory alone. High enough that the
                // core doesn't limit the copy, low enough to stay under the power limit (5070 Ti laptop: pin 2400 = 110 of
                // 140 W, the copy speed repeats to 0.1 %; a 1500 pin limits it).
                _corePin = CoreMaxMhz * 88 / 100;
                string lerr;
                // Set BEFORE the pins: if the memory pin fails after the core pin took, 'finally' must still remove the core
                // pin (both unlocks are harmless when nothing is pinned). It used to be set after both, leaving the core
                // held at a fixed clock until a reboot on cards whose driver refuses the memory pin.
                locked = true;
                if (!DryRun && _corePin > 0 && !Nvml.LockClocks(_corePin, _corePin, out lerr)) { Say("Can't hold the GPU clock for the test: " + lerr + ". The scan did not start; your settings go back."); return; }
                if (!DryRun && !Nvml.LockMemClock(_baseMhz, out lerr)) { Say("Can't hold the memory at full speed for the test: " + lerr + ". The scan did not start; your settings go back."); return; }
                vt = new VramTest();
                if (!vt.Open(0.85)) { Say("Can't start the memory test: " + vt.Error); return; }
                _journal.Replay(State, false);
                // stock speed measured again at every start / continue: today's temperature and clocks are the reference
                lock (State) if (!State.Done) State.BaseGbps = 0;
                // which options this run used: for the report (read by nothing)
                _journal.Write("OPTIONS", 0, 0, Tuning + " vram=" + (vt.Bytes >> 20) + " of " + (vt.TotalBytes >> 20) + " MB");
                int retries = 0;

                for (int guard = 0; guard < 80 && !_stop; guard++)
                {
                    KeyValuePair<string, int> n = Next(State, _driverMax, Tuning);
                    if (n.Key == "DONE")
                    {
                        if (!State.Done) Record("DONE", n.Value, 0, n.Value > 0 ? "sweet spot" : "stock is best");
                        Say(n.Value > 0 ? string.Format("Done. Best: {0:+0} MHz, confirmed for {1} without errors.", n.Value, Duration(ConfirmSeconds))
                                        : "Done. Faster memory gave no extra speed on this GPU (or failed): keep it at stock.");
                        break;
                    }
                    int seconds = SecondsFor(n.Key, State, _driverMax, BaseSeconds, CoarseSeconds, StepSeconds, ConfirmSeconds);
                    string outcome = RunStep(nv, ref vt, n.Key, n.Value, seconds, pauseC, resumeC);
                    if (outcome == "AGAIN") continue;   // stock is measured again, with the gap made up
                    if (outcome != "RETRY") retries = 0;
                    if (outcome == "RETRY" && ++retries <= 2) continue;   // the clock could not be set: the test was restarted, the same step runs again
                    if (outcome == "RETRY") Say("Can't set the memory clock, three times in a row (the journal says why). Stopped, nothing counted. Restart the PC, then press Continue.");
                    if (outcome == "STOP" || outcome == "ABORT" || outcome == "RETRY") break;
                }
            }
            catch (Exception ex) { Say("Memory scan stopped: " + ex.Message); }
            finally
            {
                try { if (vt != null) vt.Dispose(); } catch { }
                try { if (!DryRun && owned && touched && !NvCurve.SetMemOffset(0)) ResetProblem = NvCurve.LastError ?? "unknown error"; }
                catch (Exception ex) { ResetProblem = ex.Message; }
                if (locked && !DryRun) { Nvml.UnlockMemClock(); Nvml.UnlockClocks(); }
                // Closes a step this run left open (an error mid-step is no crash). Nothing open, e.g. the scan could not
                // start: no line, or a PC that can't do memory OC gets a journal and "Start over" (audit F-10).
                try
                {
                    bool open; lock (State) open = State.Pending != null;
                    if (owned && open) { _journal.Write("STOP", 0, 0, ""); lock (State) MemJournal.Apply(State, "STOP", 0, 0); }
                }
                catch { }
                try { if (nv != null) nv.Dispose(); } catch { }
                if (owned) try { gate.ReleaseMutex(); } catch { }
                if (gate != null) gate.Dispose();
                Step = ""; _running = false;
                Changed_();
            }
        }

        /// <summary>Writes the line, then updates the state the same way Replay does.</summary>
        private void Record(string kind, int mhz, double gbps, string note)
        {
            _journal.Write(kind, mhz, gbps, note);
            lock (State) { MemJournal.Apply(State, kind, mhz, gbps); MemJournal.ApplyNote(State, kind, mhz, note); }
            Changed_();
        }

        private int _lowMemMhz;        // the memory's idle clock, for the confirm's clock switches (0 = unknown: none done)
        private string _confirmNote;   // a confirm run that read slower: its line, for when measuring again clears it
        private bool _switchTried;     // the control at stock speed was done in this run
        private const int SwitchEverySeconds = 20;

        /// <summary>
        /// After a CUDA / driver error: the tested offset off the GPU FIRST, then the test opened again, up to 6 times. A
        /// CUDA error is not always a driver reset (error 700 is a bad memory address): the offset that had just failed
        /// stayed on, the one restart after 3 s ran at it, and the scan ended there, without a line in the journal and
        /// with nothing above a 30 s test (issue 3). Null = the test runs again; "" = stopped; else why not.
        /// </summary>
        private string Reopen(ref VramTest vt)
        {
            try { vt.Dispose(); } catch { }
            string why = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                Say("The driver had a problem: memory back to stock, starting the test again" + (attempt > 0 ? " (try " + (attempt + 1) + " of 6)" : "") + "…");
                bool stock = NvCurve.SetMemOffset(0);   // before the pins go: unpinned, an offset with a gap in it runs too fast
                Nvml.UnlockMemClock(); Nvml.UnlockClocks();
                if (!stock) why = "the memory clock could not be put back to stock: " + NvCurve.LastError;
                for (int i = 0; i < (attempt == 0 ? 30 : 50); i++) { if (_stop) return ""; Thread.Sleep(100); }
                if (!stock && !NvCurve.SetMemOffset(0)) continue;   // never open the test on the offset that failed
                vt = new VramTest();
                if (vt.Open(0.85)) return null;
                why = "the memory test could not start again: " + vt.Error;
                try { vt.Dispose(); } catch { }
            }
            return why;
        }

        /// <summary>
        /// One check across a memory clock switch: fill the memory at the tested clock, pin the memory to its idle clock for a
        /// moment, back up, read everything. The other checks hold one clock all the time, but a PC doing normal things
        /// (video, desktop) switches constantly. 'switched' = the GPU really went down. 'pinErr' = could not go back up.
        /// </summary>
        private long SwitchCheck(Nvml nv, VramTest vt, int mhz, out bool switched, out string pinErr)
        {
            int low = 0; string err = null;
            long bad = vt.Hold(() =>
            {
                string e;
                Nvml.UnlockClocks();
                if (Nvml.LockMemClock(_lowMemMhz, out e)) { Thread.Sleep(1500); low = nv.Read().MemMhz; }
                if (_corePin > 0 && !Nvml.LockClocks(_corePin, _corePin, out err)) return;
                Nvml.LockMemClock(_baseMhz + mhz, out err);
                Thread.Sleep(700);
            });
            switched = low > 0 && low < (_baseMhz + mhz) * 8 / 10; pinErr = err;
            return bad;
        }

        private string RunStep(Nvml nv, ref VramTest vt, string kind, int mhz, int seconds, int pauseC, int resumeC)
        {
            Step = kind; StepMhz = mhz;
            Record(kind, mhz, 0, "");   // before the clock is set: a crash from here on is this step's FAIL
            string err = null;
            if (!DryRun)
            {
                // the pins again every step: a driver reset (a failed step) drops them
                if (_corePin > 0 && !Nvml.LockClocks(_corePin, _corePin, out err)) { }
                else if (!NvCurve.SetMemOffset(mhz + _gap)) err = NvCurve.LastError;
                else Nvml.LockMemClock(_baseMhz + mhz, out err);   // pin it to the new clock (P0 + offset)
            }
            if (err != null)
            {
                Record("STOP", mhz, 0, "could not set the offset: " + err);
                // Often the driver still recovering from the step before: restart the test once or twice, then give up.
                string again = DryRun ? err : Reopen(ref vt);
                if (again == null) return "RETRY";
                Say("Can't set the memory clock: " + err + ". Stopped, nothing counted." + (again != "" && again != err ? " Also: " + again + "." : ""));
                return "ABORT";
            }
            Say(string.Format("{0} {1}…", kind == "BASE" ? "Measuring stock memory speed" : kind == "CONFIRM" ? "Confirming" : kind == "REF" ? "Measuring again" : "Testing", kind == "BASE" ? "" : mhz.ToString("+0") + " MHz"));
            var bw = new List<double>(); var clocks = new List<int>(); var cores = new List<int>(); var watts = new List<double>();
            var bwAt = new List<double>();   // seconds into the step of each bw sample (the confirm's early / late speed)
            long errors = 0; string cudaErr = null;
            int holds = 0, switches = 0, maxC = 0, maxMemC = 0, tooFast = 0; bool inSwitch = false;
            int vramMb = DryRun ? 2560 : (int)(vt.Bytes >> 20);
            LiveChecks = 0; LiveVramMb = vramMb;
            double nextSwitch = SwitchEverySeconds;
            StepEnds = Mono.Now.AddSeconds(seconds);
            DateTime stepStart = Mono.Now;
            while (Mono.Now < StepEnds && !_stop)
            {
                Sample s = nv.Read();
                int memC = NvCurve.MemoryTempC(); LiveMemC = memC;
                maxC = Math.Max(maxC, s.TempC); maxMemC = Math.Max(maxMemC, memC);
                if (s.TempC >= pauseC || memC >= MemPauseC)
                {
                    // Too hot: idle until it cools, then this step starts again (nothing counted)
                    if (memC >= MemPauseC) Say(string.Format("Memory at {0} °C: pausing until {1} °C…", memC, MemPauseC - 15));
                    else Say(string.Format("GPU at {0} °C: pausing until {1} °C…", s.TempC, resumeC));
                    // A failed read (0 °C) of the sensor that called the pause is no reading: it must not end the pause on
                    // a hot GPU (audit F-08). The 10 minute limit still ends it.
                    bool waitCore = s.TempC >= pauseC, waitMem = memC >= MemPauseC;
                    Func<bool> hotNow = () =>
                    {
                        int tc = nv.Read().TempC, mc = NvCurve.MemoryTempC();
                        return tc > resumeC || (waitCore && tc <= 0) || mc > MemPauseC - 15 || (waitMem && mc <= 0);
                    };
                    // Let go of the clock pins while it cools (pinned at full speed it barely cools), at most 10 minutes;
                    // then pin again for the step (audit F-12).
                    // Offset off first: with a gap in it (_gap) an unpinned memory could run above the clock being tested. If that
                    // fails the pins stay: it cools slower, but at the tested clock.
                    if (!DryRun && NvCurve.SetMemOffset(0)) { Nvml.UnlockMemClock(); Nvml.UnlockClocks(); }
                    DateTime coolUntil = Mono.Now.AddMinutes(10);
                    while (!_stop && hotNow() && Mono.Now < coolUntil) Thread.Sleep(1000);
                    if (!_stop && hotNow())
                    {
                        Record("STOP", mhz, 0, "too hot to go on (not counted)");
                        Say("The GPU did not cool down within 10 minutes. Stopped; nothing counted. Let it cool and press Continue.");
                        return "ABORT";
                    }
                    string perr = null;
                    if (!DryRun && !_stop)
                    {
                        if (_corePin > 0 && !Nvml.LockClocks(_corePin, _corePin, out perr)) { }
                        else if (!NvCurve.SetMemOffset(mhz + _gap)) perr = NvCurve.LastError;
                        else Nvml.LockMemClock(_baseMhz + mhz, out perr);
                    }
                    if (perr != null)
                    {
                        Record("STOP", mhz, 0, "could not set the clocks again: " + perr);
                        Say("Can't hold the clocks for the test after the pause: " + perr + ". Stopped, nothing counted.");
                        return "ABORT";
                    }
                    StepEnds = Mono.Now.AddSeconds(seconds); bw.Clear(); clocks.Clear(); cores.Clear(); watts.Clear();   // throttled readings from the hot spell don't count
                    bwAt.Clear(); stepStart = Mono.Now; holds = switches = 0; nextSwitch = SwitchEverySeconds; LiveChecks = 0;
                    continue;
                }
                double g; long bad;
                if (DryRun) { Thread.Sleep(400); g = 400 + Math.Min(mhz, 1500) * 0.03 - Math.Max(0, mhz - 1500) * 0.05; bad = mhz > 1900 ? 1 : 0; }
                else
                {
                    try { bad = vt.Pass(out g); }
                    catch (Exception ex) { cudaErr = ex.Message; bad = -1; g = 0; }
                }
                if (bad != 0) { errors = bad; break; }
                // Confirm: every 20 s one check across a memory clock switch. A GPU that doesn't switch (two tries without
                // one) is confirmed as before 0.3.8, at one clock; the journal says sw=0.
                if (kind == "CONFIRM" && !DryRun && _lowMemMhz > 0 && (Mono.Now - stepStart).TotalSeconds >= nextSwitch && !(holds >= 2 && switches == 0))
                {
                    nextSwitch += SwitchEverySeconds;
                    bool went = false; string pinErr = null; inSwitch = true;
                    try { bad = SwitchCheck(nv, vt, mhz, out went, out pinErr); }
                    catch (Exception ex) { cudaErr = ex.Message; bad = -1; }
                    if (bad != 0) { errors = bad; break; }
                    inSwitch = false; holds++; if (went) switches++;
                    if (pinErr != null)
                    {
                        Record("STOP", mhz, 0, "could not pin the clocks again: " + pinErr);
                        Say("Can't hold the clocks for the test after a clock switch: " + pinErr + ". Stopped, nothing counted.");
                        return "ABORT";
                    }
                }
                // Stock: one such check first, as the control. A card that can't take the switch at stock speed would fail every
                // confirm, and the scan would blame the offsets: no switches in this run then.
                if (kind == "BASE" && !DryRun && _lowMemMhz > 0 && !_switchTried)
                {
                    _switchTried = true;
                    bool went = false; string pinErr = null, ex0 = null; long wrong = 0;
                    try { wrong = SwitchCheck(nv, vt, 0, out went, out pinErr); } catch (Exception ex) { ex0 = ex.Message; }
                    if (ex0 != null || wrong != 0 || pinErr != null)
                    {
                        _lowMemMhz = 0;
                        Record("STOP", 0, 0, "clock switch check failed at stock (" + (ex0 ?? pinErr ?? wrong + " wrong pieces of data") + "): confirm runs at one clock");
                        string again = Reopen(ref vt);
                        if (again == null) return "RETRY";
                        if (again == "") return "STOP";
                        Say("The memory test stopped at stock speed: " + again + ". Nothing counted. Restart the PC, then press Continue.");
                        return "ABORT";
                    }
                    if (!went) _lowMemMhz = 0;   // the GPU doesn't go down: nothing to test
                    StepEnds = Mono.Now.AddSeconds(seconds); stepStart = Mono.Now; bw.Clear(); bwAt.Clear(); clocks.Clear(); cores.Clear(); watts.Clear();
                    continue;
                }
                LiveChecks = bw.Count + 1 + holds;
                bw.Add(g); bwAt.Add((Mono.Now - stepStart).TotalSeconds); LiveGbps = g;
                if (s.MemMhz > 0) { clocks.Add(s.MemMhz); LiveMemMhz = s.MemMhz; }
                if (s.CoreMhz > 0) cores.Add(s.CoreMhz);
                if (s.PowerW > 0) watts.Add(s.PowerW);
                if (DryRun) continue;
                if (kind == "BASE" && !_gapTried && clocks.Count >= 10 && (Mono.Now - stepStart).TotalSeconds >= 8)
                {
                    int ran = clocks.Skip(clocks.Count - 10).OrderBy(x => x).ElementAt(5), gap = GapOf(_baseMhz, ran);
                    if (gap > 0)
                    {
                        _gapTried = true; SetGap(gap);
                        Record("STOP", 0, 0, string.Format("the test runs the memory at {0} MHz, not {1}: {2} MHz added to every offset from here", ran, _baseMhz, gap));
                        return "AGAIN";
                    }
                }
                // The driver went back to full speed by itself: the memory now runs faster than asked. Nothing counts; measure again.
                tooFast = _gap > 0 && s.MemMhz > _baseMhz + mhz + 25 ? tooFast + 1 : 0;
                if (tooFast >= 2)
                {
                    Record("STOP", mhz, 0, string.Format("the memory ran {0} MHz, above the {1} asked (not counted)", s.MemMhz, _baseMhz + mhz));
                    SetGap(0); _gapTried = false; lock (State) State.BaseGbps = 0;
                    return "RETRY";
                }
            }
            if (_stop) { Record("STOP", mhz, 0, "stopped"); return "STOP"; }
            // No test pass finished (the step time ran out at once): nothing was checked, so nothing may count (audit F-04).
            if (errors == 0 && bw.Count == 0)
            {
                Record("STOP", mhz, 0, "no test pass completed (not counted)");
                Say("The memory step ended before one test pass finished; nothing counted. Press Continue to try again.");
                return "ABORT";
            }
            if (errors != 0)
            {
                string why = (cudaErr != null ? "CUDA / driver error: " + cudaErr : errors + " wrong pieces of data") + (inSwitch ? " after a memory clock switch" : "");
                int ran = Math.Max(1, (int)(Mono.Now - stepStart).TotalSeconds);
                Record("FAIL", mhz, 0, why + Did(bw, holds, ran, vramMb, maxC, maxMemC, switches));
                Say(string.Format("{0:+0} MHz: {1}. Going lower.", mhz, why));
                if (cudaErr != null && !DryRun)
                {
                    string again = Reopen(ref vt);
                    if (again != null)
                    {
                        if (again == "") return "STOP";
                        _journal.Write("STOP", 0, 0, "after the error: " + again);   // the result above stands; this says why the scan ended
                        Say(string.Format("{0:+0} MHz: {1}. The scan had to stop: {2}. Restart the PC, then press Continue: nothing is lost.", mhz, why, again));
                        return "ABORT";
                    }
                }
                return "FAIL";
            }
            // Another tool set its own memory offset meanwhile: this step didn't test the clock it says. (Only after a step without
            // errors: a driver reset also drops the offset, and that is a result.)
            int liveOff, offMin, offMax, offBase;
            if (!DryRun && NvCurve.MemOffset(out liveOff, out offMin, out offMax, out offBase) && Math.Abs(liveOff - mhz - _gap) > 1)
            {
                Record("STOP", mhz, 0, string.Format("the memory offset was changed from outside ({0:+0;-0;0} MHz, not {1:+0;-0;0}): not counted", liveOff, mhz + _gap));
                return "RETRY";
            }
            // The speed nine in ten passes don't beat. Other programs using the GPU (browser, desktop) only ever slow single passes
            // down, and moved the median by 1 % at the same clock; a memory repeating bad transfers slows all of them.
            double med = bw.Count == 0 ? 0 : bw.OrderBy(x => x).ElementAt(bw.Count * 9 / 10);
            int clk = clocks.Count == 0 ? 0 : clocks.OrderBy(x => x).ElementAt(clocks.Count / 2);
            int core = cores.Count == 0 ? 0 : cores.OrderBy(x => x).ElementAt(cores.Count / 2);
            // board power with the core held at one clock: what the memory adds shows as the difference to stock
            string w = watts.Count == 0 ? "" : string.Format(CultureInfo.InvariantCulture, " W={0:F1}", watts.OrderBy(x => x).ElementAt(watts.Count / 2));
            string did = Did(bw, holds, seconds, vramMb, maxC, maxMemC, switches);
            if (kind == "BASE" && !DryRun && _gap > 0 && clk > 0 && Math.Abs(clk - _baseMhz) > 25)
            {
                Record("STOP", 0, 0, string.Format("{0} MHz added, but the memory ran {1} MHz, not {2}: offsets used as they are", _gap, clk, _baseMhz));
                SetGap(0);
                return "AGAIN";
            }
            if (kind == "BASE") { _baseCore = core; _baseMedian = MedianOf(bw); Record("BASE", 0, med, string.Format("{0} MHz core {1}{2}{3}", clk, core, w, did)); return "PASS"; }
            string ran1 = string.Format("{0} MHz core {1}{2}", clk, core, w);
            bool sagRef; int sagAt; lock (State) { sagRef = State.SagRef; sagAt = State.SagMhz; }
            if (kind == "REF" && sagRef && Sagged(_baseMedian, MedianOf(bw)))
            {
                Record("STOP", mhz, 0, string.Format(CultureInfo.InvariantCulture, "stock is slower now too ({0:F1} of {1:F1} GB/s): heat or another program, not the offset; nothing counted", MedianOf(bw), _baseMedian) + did);
                Say(string.Format("The speed fell during the long run at {0:+0} MHz, but stock is slower now too: heat or another program, not the overclock. Stopped, nothing counted. Close other programs, let the GPU cool and press Continue.", sagAt));
                return "ABORT";
            }
            if (kind == "REF") { Record("REFOK", mhz, med, ran1 + did); return "PASS"; }
            // The core dropped under its pin (power / heat): the speed is not comparable with the other steps.
            if (!DryRun && _baseCore > 0 && core > 0 && core < _baseCore - 30)
            {
                Record("LIMIT", mhz, med, string.Format("core held back at {0} MHz (power / heat), not {1}", core, _baseCore) + did);
                return "LIMIT";
            }
            // Did the memory really run the clock? (a driver that ignores the offset would "pass" everything)
            if (!DryRun && clk > 0 && clk < _baseMhz + mhz - 25)
            {
                Record("LIMIT", mhz, med, string.Format("memory ran {0} MHz, not {1}", clk, _baseMhz + mhz) + did);
                return "LIMIT";
            }
            // Confirm: the speed of its first 30 s against its last minute. Before the other speed check: that one settles a doubt
            // with one-minute tests, which would not show this.
            string drift = "";
            if (kind == "CONFIRM" && seconds >= 120)
            {
                double early = MedianOf(bw.Where((x, i) => bwAt[i] < 30)), late = MedianOf(bw.Where((x, i) => bwAt[i] >= seconds - 60));
                if (early > 0 && late > 0) drift = string.Format(CultureInfo.InvariantCulture, " early={0:F1} late={1:F1}", early, late);
                if (Sagged(early, late))
                {
                    bool twice; lock (State) twice = State.SagMhz == mhz && State.SagTries > 0;
                    string fell = string.Format(CultureInfo.InvariantCulture, "speed fell from {0:F1} to {1:F1} GB/s by the last minute", early, late);
                    if (twice) { Record("SLOW", mhz, med, fell + ", twice, while stock held its speed" + w + drift + did); return "SLOW"; }
                    Record("SAG", mhz, med, fell + ": stock is measured, then the confirm runs again" + w + drift + did);
                    return "SAG";
                }
            }
            double bestBelow; string verdict; bool confirmAgain;
            lock (State) { verdict = SpeedVerdict(State, mhz, med, out bestBelow); confirmAgain = State.SuspectMhz == mhz && State.SuspectConfirm; }
            if (verdict == "MAYBE")
            {
                if (kind == "CONFIRM") _confirmNote = ran1 + did;
                Record("MAYBE", mhz, med, string.Format(CultureInfo.InvariantCulture, "{0:F1} GB/s, below {1:F1} GB/s of a lower clock: both are measured again{2}{3}", med, bestBelow, w, did));
                return "MAYBE";
            }
            if (verdict == "SLOW")
            {
                Record("SLOW", mhz, med, string.Format(CultureInfo.InvariantCulture, "{0:F1} GB/s, below the {1:F1} GB/s of a lower clock, " + SlowReadings + " times in a row{2}{3}", med, bestBelow, w, did));
                return "SLOW";
            }
            // The confirm run itself had no errors; only its speed was in doubt, and that is settled: it stands, with its own line.
            if (confirmAgain && _confirmNote != null) Record("CONFIRMED", mhz, med, _confirmNote);
            else Record(kind == "CONFIRM" ? "CONFIRMED" : "PASS", mhz, med, ran1 + drift + did);
            return "PASS";
        }

        /// <summary>What the step did, for its journal line (MemJournal.ApplyNote reads it back).</summary>
        private static string Did(List<double> bw, int holds, int seconds, int vramMb, int maxC, int maxMemC, int switches)
        {
            return string.Format(CultureInfo.InvariantCulture, " n={0} s={1} vram={2} T={3}", bw.Count + holds, seconds, vramMb, maxC)
                + (maxMemC > 0 ? " Tm=" + maxMemC : "") + (holds > 0 ? " sw=" + switches : "")
                + (bw.Count > 0 ? string.Format(CultureInfo.InvariantCulture, " bw={0:F1}-{1:F1}", bw.Min(), bw.Max()) : "") + MemJournal.P90;
        }
    }

    /// <summary>mem-journal.txt: one line per step, written BEFORE the step runs (a crash leaves it open = FAIL).</summary>
    internal sealed class MemJournal
    {
        public readonly string Path;
        private readonly object _gate = new object();
        public MemJournal(string dir, bool dryRun) { Path = System.IO.Path.Combine(dir, dryRun ? "mem-journal-dry.txt" : "mem-journal.txt"); }
        public bool HasEntries { get { return File.Exists(Path) && new FileInfo(Path).Length > 0; } }

        public void Write(string kind, int mhz, double gbps, string note)
        {
            string line = string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss} {1} {2} {3:F1} {4}", DateTime.Now, kind, mhz, gbps, note ?? "");
            byte[] b = Encoding.UTF8.GetBytes(line.TrimEnd() + "\r\n");
            lock (_gate) JournalFile.Append(Path, b);
        }

        /// <summary>The board power a BASE / PASS / CONFIRMED / SLOW line carries in its note ("W=111.7").</summary>
        public static void ApplyWatts(MemState s, string kind, int mhz, string note)
        {
            if (kind != "BASE" && kind != "PASS" && kind != "CONFIRMED" && kind != "SLOW" || note == null) return;
            int i = note.IndexOf(" W=", StringComparison.Ordinal);
            double w;
            if (i < 0 || !double.TryParse(note.Substring(i + 3).Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out w) || w <= 0) return;
            if (kind == "BASE") s.Watts[0] = w; else s.Watts[mhz] = w;
        }

        /// <summary>Marks a line whose speed is the 90th percentile of its passes; until 0.3.7 it was the median, a little lower.</summary>
        public const string P90 = " speed=p90";

        /// <summary>An unfinished scan from 0.3.7 goes on with stock measured the new way: its earlier steps are scaled once to the
        /// new stock speed, or they would look slower than they were (Best() compares within 0.5 %).</summary>
        private static void ApplySpeedKind(MemState s, string kind, string note)
        {
            if (kind != "BASE" || s.Pending != null || s.BaseGbps <= 0) return;   // Pending: the step's opening line
            if ((" " + note + " ").IndexOf(P90 + " ", StringComparison.Ordinal) < 0) { s.MedianBase = s.BaseGbps; return; }
            if (s.MedianBase > 0)
                foreach (int k in s.Gbps.Keys.ToList()) s.Gbps[k] *= s.BaseGbps / s.MedianBase;
            s.MedianBase = 0;
        }

        /// <summary>The note of a result line: the board power, and what the step did (MemDetail).</summary>
        public static void ApplyNote(MemState s, string kind, int mhz, string note)
        {
            ApplySpeedKind(s, kind, note);
            ApplyWatts(s, kind, mhz, " " + note);
            if (kind != "PASS" && kind != "CONFIRMED" && kind != "FAIL" && kind != "SLOW" && kind != "LIMIT" || note == null) return;
            var d = new MemDetail(); bool any = false;
            string n = " " + note;
            foreach (string part in note.Split(' '))
            {
                int eq = part.IndexOf('='), v; if (eq <= 0) continue;
                string key = part.Substring(0, eq), val = part.Substring(eq + 1);
                if (key == "bw") { d.Bandwidth = val; continue; }
                if (!Inv.TryInt(val, out v)) continue;
                if (key == "n") { d.Checks = v; any = true; }
                else if (key == "s") d.Seconds = v;
                else if (key == "vram") d.VramMb = v;
                else if (key == "T") d.MaxC = v;
                else if (key == "Tm") d.MaxMemC = v;
                else if (key == "sw") d.Switches = v;
            }
            if (kind != "PASS" && kind != "CONFIRMED")
            {
                int end = new[] { n.IndexOf(" W=", StringComparison.Ordinal), n.IndexOf(" n=", StringComparison.Ordinal) }.Where(x => x >= 0).DefaultIfEmpty(n.Length).Min();
                d.Why = n.Substring(0, end).Trim();
                if (d.Why.Length == 0) d.Why = null;
            }
            if (any || d.Why != null) s.Detail[mhz] = d; else s.Detail.Remove(mhz);
        }

        public static void Apply(MemState s, string kind, int mhz, double gbps)
        {
            switch (kind)
            {
                case "RESET": s.Clear(); return;
                case "BASE": if (gbps > 0) { s.BaseGbps = gbps; s.Pending = null; s.SessionGbps.Clear(); s.NoSuspect(); s.NoSag(); } else { s.Pending = kind; s.PendingMhz = 0; } return;
                case "TEST": case "CONFIRM": case "REF": s.Pending = kind; s.PendingMhz = mhz; return;
                case "STOP": s.Pending = null; return;
                case "MAYBE":
                    if (s.SuspectMhz != mhz)
                    {
                        s.NoSuspect(); s.SuspectMhz = mhz; s.SuspectConfirm = s.Pending == "CONFIRM";
                        double top = s.BaseGbps;
                        foreach (KeyValuePair<int, double> kv in s.SessionGbps) if (kv.Key < mhz && kv.Value > top) { top = kv.Value; s.SuspectRef = kv.Key; }
                    }
                    s.SuspectTries++; s.SuspectRefGbps = 0; s.Pending = null; return;
                case "SAG":
                    s.Pending = null; s.NoSuspect();
                    if (s.SagMhz != mhz) { s.NoSag(); s.SagMhz = mhz; }
                    s.SagTries++; s.SagRef = true;
                    if (s.ConfirmedMhz == mhz) s.ConfirmedMhz = 0;
                    s.Done = false;
                    return;
                case "REFOK":
                    if (s.SagRef && mhz == 0) { s.SagRef = false; s.Pending = null; return; }   // stock held its speed; the first, cooler reading stays the reference
                    // the newer, longer reading replaces the one that made the other clock look slower
                    s.Pending = null; s.SuspectRefGbps = gbps;
                    if (mhz == 0) s.BaseGbps = gbps; else { s.Gbps[mhz] = gbps; s.SessionGbps[mhz] = gbps; }
                    return;
                case "PASS":
                case "CONFIRMED":
                    s.Pending = null; if (mhz == s.SuspectMhz) s.NoSuspect();
                    if (mhz > s.PassMhz) s.PassMhz = mhz;
                    s.Gbps[mhz] = gbps; s.SessionGbps[mhz] = gbps; s.Result[mhz] = "pass";
                    if (kind == "CONFIRMED") { s.ConfirmedMhz = mhz; s.NoSag(); }
                    return;
                case "FAIL":
                    s.Pending = null; s.NoSuspect(); s.NoSag();
                    if (s.FailMhz == 0 || mhz < s.FailMhz) s.FailMhz = mhz;
                    s.Result[mhz] = "errors"; s.Gbps.Remove(mhz); s.SessionGbps.Remove(mhz);
                    if (s.PassMhz >= mhz) s.PassMhz = s.Result.Where(kv => kv.Key < mhz && kv.Value == "pass").Select(kv => kv.Key).DefaultIfEmpty(0).Max();
                    if (s.ConfirmedMhz >= mhz) s.ConfirmedMhz = 0;
                    s.Done = false;
                    return;
                case "SLOW":
                    s.Pending = null; s.NoSuspect(); s.NoSag();
                    if (s.SlowMhz == 0 || mhz < s.SlowMhz) s.SlowMhz = mhz;
                    s.Result[mhz] = "slower"; s.Gbps[mhz] = gbps; s.SessionGbps[mhz] = gbps;
                    Unpass(s, mhz);
                    return;
                case "LIMIT":
                    s.Pending = null; s.NoSuspect(); s.NoSag();
                    if (s.LimitMhz == 0 || mhz < s.LimitMhz) s.LimitMhz = mhz;
                    s.Result[mhz] = "not reached"; s.Gbps.Remove(mhz); s.SessionGbps.Remove(mhz);
                    Unpass(s, mhz);
                    return;
                case "DONE": s.Pending = null; s.Done = true; return;
            }
        }

        /// <summary>An offset that passed before (e.g. its 1-minute test) and now is SLOW / LIMIT (e.g. in the long confirm)
        /// is no longer a pass: the highest pass and the confirm under it go back too (audit F-13).</summary>
        private static void Unpass(MemState s, int mhz)
        {
            if (s.PassMhz >= mhz) s.PassMhz = s.Result.Where(kv => kv.Key < mhz && kv.Value == "pass").Select(kv => kv.Key).DefaultIfEmpty(0).Max();
            if (s.ConfirmedMhz >= mhz) { s.ConfirmedMhz = 0; s.Done = false; }
        }

        /// <summary>The journal line of a memory step that was started and never got a result, or null. Replay's reading,
        /// nothing written: for the startup / wake reapply (audit FB-03).</summary>
        public string OpenStep()
        {
            if (!File.Exists(Path)) return null;
            var s = new MemState(); string open = null;
            foreach (string raw in JournalFile.ReadCompleteLines(Path))
            {
                string[] f = raw.Split(' ');
                if (f.Length < 5) continue;
                int mhz; double g;
                if (!Inv.TryInt(f[3], out mhz) || !double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out g)) continue;
                Apply(s, f[2], mhz, g);
                open = s.Pending != null ? (f[2] == "BASE" || f[2] == "TEST" || f[2] == "CONFIRM" || f[2] == "REF" ? raw : open) : null;
            }
            return open;
        }

        private static int NumberAfter(string line, string mark)
        {
            int a = line.IndexOf(mark, StringComparison.Ordinal), v; if (a < 0) return 0;
            a += mark.Length; int b = a; while (b < line.Length && char.IsDigit(line[b])) b++;
            return Inv.TryInt(line.Substring(a, b - a), out v) ? v : 0;
        }

        /// <summary>A "memory ran X MHz, not Y" line where X is the clock stock was measured at plus the whole offset.</summary>
        private static bool OffsetTook(string line, int mhz, int baseRan)
        {
            int ran = NumberAfter(line, " memory ran "), asked = NumberAfter(line, " MHz, not ");
            return baseRan > 0 && ran > 0 && MemScan.GapOf(asked - mhz, baseRan) > 0 && Math.Abs(ran - baseRan - mhz) <= 5;
        }

        /// <summary>Rebuilds the state. A step left open (crash / freeze) is written down as a FAIL if resolveCrash; returns that message.</summary>
        public string Replay(MemState s, bool resolveCrash)
        {
            lock (s)
            {
                s.Clear();
                if (!File.Exists(Path)) return null;
                string[] lines = JournalFile.ReadCompleteLines(Path);
                int baseRan = 0; bool wrongLimit = false;
                foreach (string raw in lines)
                {
                    string[] f = raw.Split(' ');
                    if (f.Length < 5) continue;
                    int mhz; double g;
                    if (!Inv.TryInt(f[3], out mhz) || !double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out g)) continue;
                    // Until 0.3.7: a driver that runs the test under full speed (see MemScan._gap) made every offset "not reached"
                    // although it was fully applied, and then "stock is best". Neither is a result.
                    if (f[2] == "BASE" && g > 0) baseRan = NumberAfter(raw, " " + f[4] + " ");
                    if (f[2] == "LIMIT" && OffsetTook(raw, mhz, baseRan)) { wrongLimit = true; Apply(s, "STOP", mhz, 0); continue; }
                    if (f[2] == "DONE" && mhz == 0 && wrongLimit && s.Best() == 0) { Apply(s, "STOP", 0, 0); continue; }
                    Apply(s, f[2], mhz, g);
                    ApplyNote(s, f[2], mhz, f.Length > 5 ? string.Join(" ", f, 5, f.Length - 5) : "");
                }
                if (s.Pending == null || !resolveCrash) return null;
                if (s.Pending == "BASE" || (s.Pending == "REF" && s.PendingMhz == 0)) { Write("STOP", 0, 0, "crash while measuring stock (not counted)"); Apply(s, "STOP", 0, 0); return "The last memory scan stopped while measuring the stock speed (nothing counted)."; }
                int at = s.PendingMhz;
                const string crash = "crash/freeze/driver reset during this step (found on restart)";
                Write("FAIL", at, 0, crash);
                Apply(s, "FAIL", at, 0); ApplyNote(s, "FAIL", at, crash);
                return string.Format("The last memory scan stopped while testing {0:+0} MHz (crash or freeze). That offset counts as unstable; Continue goes on below it.", at);
            }
        }
    }
}
