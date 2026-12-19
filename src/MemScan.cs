using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GpuLab
{
    /// <summary>What the memory scan knows. Rebuilt from mem-journal.txt, the same way the core scan's plan is.</summary>
    internal sealed class MemState
    {
        public double BaseGbps;                  // bandwidth at stock (0 = not measured yet)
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
        public string Pending;                   // TEST / CONFIRM started, no result yet
        public int PendingMhz;
        public bool Done;

        public void Clear()
        {
            BaseGbps = 0; PassMhz = FailMhz = SlowMhz = LimitMhz = ConfirmedMhz = 0; Gbps.Clear(); Result.Clear(); Watts.Clear(); SessionGbps.Clear(); Pending = null; PendingMhz = 0; Done = false;
        }

        /// <summary>The upper bound: nothing at or above it is worth testing.</summary>
        public int Ceiling(int driverMax)
        {
            int c = driverMax;
            foreach (int x in new[] { FailMhz, SlowMhz, LimitMhz }) if (x > 0 && x <= c) c = x - 1;
            return c;
        }

        /// <summary>
        /// The sweet spot: the lowest passing offset within 0.5 % of the best bandwidth seen (measurements repeat to ~0.1 %). Past it the memory may still pass
        /// but gives (almost) nothing more, and on GDDR6X / GDDR7 it is getting closer to the point where it slows down.
        /// 0 = none (stock is best or nothing passed).
        /// </summary>
        public int Best()
        {
            var ok = Gbps.Where(kv => kv.Key > 0 && kv.Key <= PassMhz && (FailMhz == 0 || kv.Key < FailMhz) && Result.ContainsKey(kv.Key) && Result[kv.Key] == "pass").ToList();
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
    ///          CONFIRM): the memory is already repeating bad
    ///          transfers (GDDR6X / GDDR7 error correction). Treated as the top: going higher only gets worse.
    ///   LIMIT  the GPU never ran the memory at that clock (driver / power): a ceiling, not instability
    ///   PASS   no errors, ran the clock; its bandwidth is kept
    /// Coarse steps up to the first FAIL / SLOW, then halving down to 50 MHz, then the sweet spot (MemState.Best) gets a
    /// 5-minute confirm. The offset is always back at 0 when the scan ends; a crash mid-step counts as a FAIL.
    /// </summary>
    internal sealed class MemScan
    {
        public const int CoarseMhz = 200, FineMhz = 50, MarginMhz = 50;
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
        public event Action<string> Status;
        public event Action Changed;

        public readonly MemState State = new MemState();
        public volatile string Step = "";        // what runs now, for the window
        public DateTime StepEnds;
        public volatile int StepMhz;
        public double LiveGbps; public volatile int LiveMemMhz, LiveMemC;
        /// <summary>Memory junction temperature that pauses the scan (GDDR6X throttles itself near 110 °C), on cards that report it.</summary>
        public const int MemPauseC = 100;

        private readonly MemJournal _journal;
        private int _driverMax, _baseMhz;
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

        /// <summary>How long a step runs: BASE / CONFIRM fixed; a TEST of the open climb is short, one near the edge long.</summary>
        public static int SecondsFor(string kind, MemState s, int driverMax, int baseS, int coarseS, int stepS, int confirmS)
        {
            if (kind == "BASE") return baseS;
            if (kind == "CONFIRM") return confirmS;
            int c, l, h;
            lock (s) return Open(s, driverMax, out c, out l, out h) ? coarseS : stepS;
        }

        /// <summary>The next step, from the state alone (also tested off the GPU). Kind: BASE / TEST / CONFIRM / DONE.</summary>
        public static KeyValuePair<string, int> Next(MemState s, int driverMax)
        {
            if (s.BaseGbps <= 0) return new KeyValuePair<string, int>("BASE", 0);
            int ceil, lo, hi;
            bool open = Open(s, driverMax, out ceil, out lo, out hi);
            // Steps are whole FineMhz: with a driver maximum that isn't one (+1025), the climb ends at +1000, not at the
            // maximum, or it would test +1000 again and again (audit F-09).
            int top = ceil / FineMhz * FineMhz;
            if (open && lo < top) return new KeyValuePair<string, int>("TEST", Math.Min(lo + CoarseMhz, top));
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
                try { owned = gate.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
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

                for (int guard = 0; guard < 80 && !_stop; guard++)
                {
                    KeyValuePair<string, int> n = Next(State, _driverMax);
                    if (n.Key == "DONE")
                    {
                        if (!State.Done) Record("DONE", n.Value, 0, n.Value > 0 ? "sweet spot" : "stock is best");
                        Say(n.Value > 0 ? string.Format("Done. Best: {0:+0} MHz, confirmed for {1} without errors.", n.Value, Duration(ConfirmSeconds))
                                        : "Done. Faster memory gave no extra speed on this GPU (or failed): keep it at stock.");
                        break;
                    }
                    int seconds = SecondsFor(n.Key, State, _driverMax, BaseSeconds, CoarseSeconds, StepSeconds, ConfirmSeconds);
                    string outcome = RunStep(nv, ref vt, n.Key, n.Value, seconds, pauseC, resumeC);
                    if (outcome == "STOP" || outcome == "ABORT") break;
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
            lock (State) { MemJournal.Apply(State, kind, mhz, gbps); MemJournal.ApplyWatts(State, kind, mhz, note); }
            Changed_();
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
                else if (!NvCurve.SetMemOffset(mhz)) err = NvCurve.LastError;
                else Nvml.LockMemClock(_baseMhz + mhz, out err);   // pin it to the new clock (P0 + offset)
            }
            if (err != null)
            {
                Record("STOP", mhz, 0, "could not set the offset");
                Say("Can't set the memory clock: " + err + ". Stopped, nothing counted.");
                return "ABORT";
            }
            Say(string.Format("{0} {1}…", kind == "BASE" ? "Measuring stock memory speed" : kind == "CONFIRM" ? "Confirming" : "Testing", kind == "BASE" ? "" : mhz.ToString("+0") + " MHz"));
            var bw = new List<double>(); var clocks = new List<int>(); var cores = new List<int>(); var watts = new List<double>();
            var bwAt = new List<double>();   // seconds into the step of each bw sample (the confirm's early / late speed)
            long errors = 0; string cudaErr = null;
            StepEnds = Mono.Now.AddSeconds(seconds);
            DateTime stepStart = Mono.Now;
            while (Mono.Now < StepEnds && !_stop)
            {
                Sample s = nv.Read();
                int memC = NvCurve.MemoryTempC(); LiveMemC = memC;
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
                    if (!DryRun) { Nvml.UnlockMemClock(); Nvml.UnlockClocks(); }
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
                        else Nvml.LockMemClock(_baseMhz + mhz, out perr);
                    }
                    if (perr != null)
                    {
                        Record("STOP", mhz, 0, "could not pin the clocks again");
                        Say("Can't hold the clocks for the test after the pause: " + perr + ". Stopped, nothing counted.");
                        return "ABORT";
                    }
                    StepEnds = Mono.Now.AddSeconds(seconds); bw.Clear(); clocks.Clear(); cores.Clear(); watts.Clear();   // throttled readings from the hot spell don't count
                    bwAt.Clear(); stepStart = Mono.Now;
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
                bw.Add(g); bwAt.Add((Mono.Now - stepStart).TotalSeconds); LiveGbps = g;
                if (s.MemMhz > 0) { clocks.Add(s.MemMhz); LiveMemMhz = s.MemMhz; }
                if (s.CoreMhz > 0) cores.Add(s.CoreMhz);
                if (s.PowerW > 0) watts.Add(s.PowerW);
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
                string why = cudaErr != null ? "CUDA / driver error: " + cudaErr : errors + " wrong pieces of data";
                Record("FAIL", mhz, 0, why);
                Say(string.Format("{0:+0} MHz: {1}. Going lower.", mhz, why));
                if (cudaErr != null && !DryRun)
                {
                    // the driver reset: the test's memory is gone, open it again (and the offset is back at 0)
                    try { vt.Dispose(); } catch { }
                    Thread.Sleep(3000);
                    vt = new VramTest();
                    if (!vt.Open(0.85)) { Say("The memory test could not restart after the driver reset: " + vt.Error); return "ABORT"; }
                }
                return "FAIL";
            }
            double med = bw.Count == 0 ? 0 : bw.OrderBy(x => x).ElementAt(bw.Count / 2);
            int clk = clocks.Count == 0 ? 0 : clocks.OrderBy(x => x).ElementAt(clocks.Count / 2);
            int core = cores.Count == 0 ? 0 : cores.OrderBy(x => x).ElementAt(cores.Count / 2);
            // board power with the core held at one clock: what the memory adds shows as the difference to stock
            string w = watts.Count == 0 ? "" : string.Format(CultureInfo.InvariantCulture, " W={0:F1}", watts.OrderBy(x => x).ElementAt(watts.Count / 2));
            if (kind == "BASE") { _baseCore = core; Record("BASE", 0, med, string.Format("{0} MHz core {1}{2}", clk, core, w)); return "PASS"; }
            // The core dropped under its pin (power / heat): the speed is not comparable with the other steps.
            if (!DryRun && _baseCore > 0 && core > 0 && core < _baseCore - 30)
            {
                Record("LIMIT", mhz, med, string.Format("core held back at {0} MHz (power / heat), not {1}", core, _baseCore));
                return "LIMIT";
            }
            // Did the memory really run the clock? (a driver that ignores the offset would "pass" everything)
            if (!DryRun && clk > 0 && clk < _baseMhz + mhz - 25)
            {
                Record("LIMIT", mhz, med, string.Format("memory ran {0} MHz, not {1}", clk, _baseMhz + mhz));
                return "LIMIT";
            }
            double bestBelow;
            lock (State) bestBelow = SlowAgainst(State, mhz, med);
            if (bestBelow > 0)
            {
                Record("SLOW", mhz, med, string.Format(CultureInfo.InvariantCulture, "{0:F1} GB/s, below the {1:F1} GB/s of a lower clock this session{2}", med, bestBelow, w));
                return "SLOW";
            }
            // Confirm: the speed of the first 30 s and of the last minute, written down only (no verdict yet: whether it
            // sags as the memory warms, and by how much, has not been measured on real cards). Read by nothing.
            string drift = "";
            if (kind == "CONFIRM" && seconds >= 120)
            {
                var early = bw.Where((x, i) => bwAt[i] < 30).OrderBy(x => x).ToList();
                var late = bw.Where((x, i) => bwAt[i] >= seconds - 60).OrderBy(x => x).ToList();
                if (early.Count > 0 && late.Count > 0)
                    drift = string.Format(CultureInfo.InvariantCulture, " early={0:F1} late={1:F1}", early[early.Count / 2], late[late.Count / 2]);
            }
            Record(kind == "CONFIRM" ? "CONFIRMED" : "PASS", mhz, med, string.Format("{0} MHz core {1}{2}{3}", clk, core, w, drift));
            return "PASS";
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

        public static void Apply(MemState s, string kind, int mhz, double gbps)
        {
            switch (kind)
            {
                case "RESET": s.Clear(); return;
                case "BASE": if (gbps > 0) { s.BaseGbps = gbps; s.Pending = null; s.SessionGbps.Clear(); } else { s.Pending = kind; s.PendingMhz = 0; } return;
                case "TEST": case "CONFIRM": s.Pending = kind; s.PendingMhz = mhz; return;
                case "STOP": s.Pending = null; return;
                case "PASS":
                case "CONFIRMED":
                    s.Pending = null;
                    if (mhz > s.PassMhz) s.PassMhz = mhz;
                    s.Gbps[mhz] = gbps; s.SessionGbps[mhz] = gbps; s.Result[mhz] = "pass";
                    if (kind == "CONFIRMED") s.ConfirmedMhz = mhz;
                    return;
                case "FAIL":
                    s.Pending = null;
                    if (s.FailMhz == 0 || mhz < s.FailMhz) s.FailMhz = mhz;
                    s.Result[mhz] = "errors"; s.Gbps.Remove(mhz); s.SessionGbps.Remove(mhz);
                    if (s.PassMhz >= mhz) s.PassMhz = s.Result.Where(kv => kv.Key < mhz && kv.Value == "pass").Select(kv => kv.Key).DefaultIfEmpty(0).Max();
                    if (s.ConfirmedMhz >= mhz) s.ConfirmedMhz = 0;
                    s.Done = false;
                    return;
                case "SLOW":
                    s.Pending = null;
                    if (s.SlowMhz == 0 || mhz < s.SlowMhz) s.SlowMhz = mhz;
                    s.Result[mhz] = "slower"; s.Gbps[mhz] = gbps; s.SessionGbps[mhz] = gbps;
                    Unpass(s, mhz);
                    return;
                case "LIMIT":
                    s.Pending = null;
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
                open = s.Pending != null ? (f[2] == "BASE" || f[2] == "TEST" || f[2] == "CONFIRM" ? raw : open) : null;
            }
            return open;
        }

        /// <summary>Rebuilds the state. A step left open (crash / freeze) is written down as a FAIL if resolveCrash; returns that message.</summary>
        public string Replay(MemState s, bool resolveCrash)
        {
            lock (s)
            {
                s.Clear();
                if (!File.Exists(Path)) return null;
                string[] lines = JournalFile.ReadCompleteLines(Path);
                foreach (string raw in lines)
                {
                    string[] f = raw.Split(' ');
                    if (f.Length < 5) continue;
                    int mhz; double g;
                    if (!Inv.TryInt(f[3], out mhz) || !double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out g)) continue;
                    Apply(s, f[2], mhz, g);
                    ApplyWatts(s, f[2], mhz, raw);
                }
                if (s.Pending == null || !resolveCrash) return null;
                if (s.Pending == "BASE") { Write("STOP", 0, 0, "crash while measuring stock (not counted)"); Apply(s, "STOP", 0, 0); return "The last memory scan stopped while measuring the stock speed (nothing counted)."; }
                int at = s.PendingMhz;
                Write("FAIL", at, 0, "crash/freeze/driver reset during this step (found on restart)");
                Apply(s, "FAIL", at, 0);
                return string.Format("The last memory scan stopped while testing {0:+0} MHz (crash or freeze). That offset counts as unstable; Continue goes on below it.", at);
            }
        }
    }
}
