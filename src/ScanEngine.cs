using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace GpuLab
{
    internal enum StepResult { Pass, Fail, Limit, Stopped, Abort }

    /// <summary>
    /// The auto-tuner. For each planned voltage (low → high) it searches the highest clock that survives a step of
    /// CUDA (bit-exact result checks) + the 3D load running together, then confirms it with a longer run that also
    /// pulses the load. The search itself is Search.Next / Search.Apply (Lab.cs); this class runs the steps.
    ///
    /// What a step may conclude, and nothing else:
    ///   PASS   the GPU really ran the clock (measured) for the whole step with correct results.
    ///   FAIL   wrong CUDA result, CUDA / driver error (TDR), GPU stopped responding, 3D load froze twice in a row.
    ///   LIMIT  stable but the GPU never reached the clock (power / heat limit, or the driver refused the offset):
    ///          a ceiling, not instability.
    /// Everything else (load window closed, sensors gone, loads won't start, another tool rewriting the curve) STOPS the
    /// scan without a result, because a wrong FAIL is permanent: the journal replays it on every start.
    ///
    /// Every step is written to the journal before it runs; the curve goes back to stock at the end / on Stop.
    /// </summary>
    internal sealed class ScanEngine
    {
        public event Action<string> Status;
        public event Action Changed;
        /// <summary>A curve's game clocks are measured (GameClocks); all that are known so far, a new dictionary every time.</summary>
        public event Action<Dictionary<string, GameClocks>> Measured;
        /// <summary>For the game clocks at the end of the scan: what the picks are worked out from. Mhz 0 = not measured.</summary>
        public UsualLoad Usual; public int MarginMhz = Search.DefaultMarginMhz;
        public volatile string StepText = "";   // StepKind GAME: what runs

        public bool DryRun;                    // machinery test: never writes the curve, results are simulated
        public int StepSeconds = 30, ConfirmSeconds = 120;
        public int CoarseMhz = Search.CoarseMhz, MaxBelowMhz = Search.MaxBelowStockMhz;   // the user's climb step and lowest clock
        public int TypicalMv, TypicalMhz;      // the profile's full-load point (warm-up goal); 0 = unknown
        public string RangeText = "";          // the voltage range, for the journal
        public int PauseAtC = 80, ResumeAtC = 65;     // replaced at scan start by this GPU's own throttle point (Nvml.PauseAtC)
        public int MaxAboveStockMhz = Search.DefaultMaxAboveStockMhz;   // the user's ceiling; the driver's offset range caps it too
        public int VoltSlackMv = 25;                // the GPU must really run the tested voltage (a hot GPU picks a much higher one by itself)
        public int ReachToleranceMhz = 30;            // two clock bins: the stock curve itself moves ~20 MHz with temperature
        public int ColdBelowMhz = 400;                // this far under the target is not a power limit, it's the low-power clock
        public int WarmUpSeconds = 90;
        /// <summary>After a confirm run's own time: the load climbs from the check alone to the heaviest, whatever the clock does. The GPU
        /// then slides down the curve under test as in a heavy game, and must still calculate right. The confirm itself runs the
        /// heaviest load that HOLDS the clock, and that can be far from the most the voltage meets: 860 mV / 2640 MHz was proven at
        /// 98 W, the check alone draws 115 W there at 2580-2595 MHz (140 W RTX 5070 Ti laptop, 2026-12-23).</summary>
        public const int HeavySeconds = 40;
        // Cold check: cool to about the GPU's idle temperature (from the profile; 0 = unknown), then a short burst
        public int IdleTempC;
        public int ColdBurstSeconds = 24, ColdLightSeconds = 12, ColdMaxWaitSeconds = 360;

        public volatile ScanPoint Current; public volatile int CurrentMhz; public DateTime StepEnds; public volatile string StepKind = "";
        public volatile Sample Live;
        public bool Running { get { return _running; } }

        private readonly Journal _journal;
        private readonly List<ScanPoint> _plan;
        private List<CurvePoint> _stock;
        private CudaLoad _cuda;
        private GlLoad _gl;
        private readonly LoadFill _fill = new LoadFill();   // heavy share of the test load (see LoadFill)
        private Nvml _nvml;
        private Thread _thread;
        private volatile bool _stop, _running;
        private string _abort;
        private int _maxAbove = Search.DefaultMaxAboveStockMhz, _minMhz, _rmin, _rmax;

        private enum Outcome { Pass, Fail, FailRestart, Limit, Stopped, Abort, Hot, Stall, Dropped, Cold, VoltJump, NoVolt }

        public ScanEngine(Journal journal, List<ScanPoint> plan) { _journal = journal; _plan = plan; }

        public void Start()
        {
            if (_running) return;
            _running = true; _stop = false; _abort = null;
            _thread = new Thread(Run) { IsBackground = true, Name = "Scan" };
            _thread.Start();
        }

        public void Stop() { _stop = true; }

        /// <summary>Waits for the scan thread to write its STOP line and put the curve back. True if it ended in time.</summary>
        public bool Join(int ms) { Thread t = _thread; return t == null || t.Join(ms); }

        // The window may already be gone (closed mid-scan): a listener must never take the scan thread, and with it
        // the whole host process, down.
        private volatile string _last, _failText; private DateTime _failAt; private int _failed;   // for the load window: how the step before ended, clocks that failed in this run
        /// <summary>Puts what runs now on the picture of the load window (LabForm, twice a second).</summary>
        public void ShowNote()
        {
            GlLoad g = _gl; CudaLoad c = _cuda; if (g == null || c == null || g.Closed) return;
            ScanPoint sp = Current; string kind = StepKind; DateTime ends = StepEnds; int secs = (int)(ends - Mono.Now).TotalSeconds; var n = new LoadNote { Now = Live, Last = _last == null ? null : "Before: " + _last };
            string load = _fill.Light ? "a light load" : _fill.Fill < 0.995 ? "a " + (int)Math.Round(100 * Math.Max(0, _fill.Fill)) + " % heavy load" : "the heaviest load";
            if (kind == "GAME" && secs >= 0) { n.Title = "SCAN · finished setting: " + StepText; n.Why = "Measures what this setting really runs at in games."; }
            else if (sp != null && secs >= -2)
            {
                n.Title = "SCAN · " + (kind == "CONFIRM" ? "confirming " : kind == "COLD" ? "cold check " : "testing ") + CurrentMhz + " MHz @ " + sp.VoltageMv + " mV";
                n.Why = kind == "CONFIRM" ? "2-minute proof: the load jumps up and down on purpose, as in games." : kind == "COLD" ? "Does this clock also start clean on a cool GPU?"
                    : "Is this clock stable? Now with " + load + ", the heaviest at which the clock holds.";
            }
            else { n.Title = kind == "COLDWAIT" ? "SCAN · cooling down for the cold check" : "SCAN · getting ready for the next test"; n.Why = kind == "COLDWAIT" ? "The cold check starts by itself once the GPU is cool enough." : "The load warms the GPU up or settles before the next step."; secs = -1; }
            if (secs >= 0) n.Left = secs + " s left";
            long wrong = Interlocked.Read(ref c.Mismatches) + g.WrongPictures; bool just = _failText != null && (Mono.Now - _failAt).TotalSeconds < 15; n.Bad = wrong > 0 || just;   // the step ends at the first error: keep it on screen for a while
            n.Check = wrong > 0 ? "ERROR: " + (g.WrongPictures > 0 ? "wrong pixels in the 3D scene" : "wrong calculation result") : just ? _failText
                : "No errors in this test · " + Interlocked.Read(ref c.Launches).ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " calculations and " + g.Pictures + " pictures checked";
            if (_failed > 0) n.Last += " · " + _failed + " failed so far";
            g.Note = n;
        }
        private void Say(string s) { try { var h = Status; if (h != null) h(s); } catch { } }
        private void Changed_() { try { var h = Changed; if (h != null) h(); } catch { } }

        private void Run()
        {
            Mutex gate = null; bool owned = false;
            try
            {
                KeepAwake.On();   // this thread only: cleared when the scan thread ends
                gate = new Mutex(false, ScanLock.Name);
                try { owned = gate.WaitOne(ScanLock.Wait); } catch (AbandonedMutexException) { owned = true; }
                if (!owned) { Say("Another GPU curve lab window is already scanning."); return; }

                _nvml = new Nvml();
                if (!_nvml.Ok) { Say("Can't read the GPU sensors (NVML), so a test could not be checked. Nothing was changed."); return; }
                if (_nvml.Count > 1) { Say("This PC has " + _nvml.Count + " NVIDIA GPUs. The lab can only tune a PC with one. Nothing was changed."); return; }
                if (!_plan.Any(p => p.Scheduled)) { Say("Nothing to scan: profile the GPU first."); return; }
                PauseAtC = _nvml.PauseAtC(); ResumeAtC = PauseAtC - 15;
                Say("Preparing: curve back to stock, starting the loads…");
                if (!DryRun && !NvCurve.ResetToStock()) { Say("Can't write the curve: " + NvCurve.LastError + ". Run as Administrator."); return; }
                // Memory at stock too: a memory overclock's errors would be counted against the core clock being tested.
                int mo, mmin, mmax, mbase;
                if (!DryRun && NvCurve.MemOffset(out mo, out mmin, out mmax, out mbase) && mo != 0 && !NvCurve.SetMemOffset(0)) { Say("Can't put the memory clock back to stock: " + NvCurve.LastError + ". Run as Administrator."); return; }
                Thread.Sleep(1000);
                int lowBy;
                _stock = StockRef.Read(out lowBy);
                if (_stock == null || _stock.Count == 0) { Say("Can't read the curve: " + NvCurve.LastError); return; }
                // With a curve applied, the plan was read from it, and the driver can hold points just under the flat part above
                // their own stock clock while it reports no offset there (seen on an RTX 3050 laptop: 1372 MHz at 687 mV,
                // 1219 at 693). The search must start from the real stock clock. (A bin or two is only temperature.)
                if (!DryRun)
                    foreach (ScanPoint sp in _plan)
                    {
                        CurvePoint real = Smart.Lift(_stock, null, TypicalMv, TypicalMhz).FirstOrDefault(p => p.Slot == sp.Slot);
                        if (real != null && real.OffsetMhz == 0 && real.BaseMhz < sp.StockMhz - 2 * Search.FineMhz) sp.StockMhz = real.BaseMhz;
                    }
                int rmin, rmax; NvCurve.CoreRange(out rmin, out rmax);
                _maxAbove = rmax > 0 ? Math.Min(MaxAboveStockMhz, rmax) : MaxAboveStockMhz;
                _rmin = rmin; _rmax = rmax;
                // Lower than this and the top points can't be pulled down to it. A GPU clock cap covers that gap (top
                // points stay above the flat clock, below their stock, unused): if the card takes a cap, there is no floor.
                _minMhz = rmin < 0 ? _stock.Max(p => p.BaseMhz) + rmin : 0;
                if (_minMhz > 0 && !DryRun)
                {
                    string capErr;
                    if (Nvml.LockMaxClock(_stock.Max(p => p.BaseMhz), out capErr)) { Nvml.UnlockClocks(); _minMhz = 0; }
                    else Say("Note: " + capErr + ", so clocks under " + _minMhz + " MHz can't be tested.");
                }
                string err = OpenLoads(true);
                if (err != null) { Say(err); return; }

                // which settings this run used: for the report (read by nothing)
                _journal.Write("OPTIONS", 0, 0, RangeText + ", clock held, up to stock +" + _maxAbove + " MHz, " + (lowBy > 0 ? "stock curve read " + lowBy + " MHz too low at rest (corrected), " : "")
                    + new ScanTuning { CoarseMhz = CoarseMhz, MaxBelowMhz = MaxBelowMhz, StepSeconds = StepSeconds, ConfirmSeconds = ConfirmSeconds });
                Smart.Reopen(_plan, _maxAbove);   // points that stopped at an older, lower ceiling
                // voltages an earlier run had to leave out because the clocks could not be held that low: now they can
                if (_minMhz == 0) foreach (ScanPoint sp in _plan) if (sp.Scheduled && sp.State == "limited" && sp.Untried) sp.State = "planned";
                // Search every open voltage, then cold-check what was found. A cold failure reopens that voltage:
                // it is searched again under the failed clock and checked cold again.
                for (int round = 0; round < 6 && !_stop; round++)
                {
                    int hint = 0;
                    foreach (ScanPoint sp in _plan.OrderBy(p => p.VoltageMv))
                    {
                        if (_stop) break;
                        if (sp.State == "done") { hint = Math.Max(hint, sp.StableMhz); continue; }
                        if (Smart.ProofGone(_plan, sp)) sp.State = "planned";
                        if (!sp.Todo) continue;
                        Current = sp; sp.State = "testing"; Changed_();
                        if (!SearchPoint(sp, hint)) break;   // stopped / aborted
                        if (sp.State == "done") hint = Math.Max(hint, sp.StableMhz);
                        Changed_();
                    }
                    if (_stop) break;
                    if (_plan.Any(p => p.ColdDue) && !ColdPhase()) break;
                    if (!_plan.Any(p => p.Todo) && !GamePhase()) break;
                    if (!_plan.Any(p => p.Todo || p.ColdDue)) break;
                    // a voltage failed cold, or with a finished curve: back to the hot search, on warm loads
                    string e = RestartLoads(); if (e != null) { _abort = e; _stop = true; break; }
                }
                // The curve goes back BEFORE the closing line: it used to say "back to stock" first and never looked at
                // the result (audit FB-11). The finally below still resets, whatever happens here.
                string left = DryRun ? null : PutBack();
                string also = left == null ? "" : " " + left;
                if (_abort != null) Say("Scan stopped: " + _abort + " Nothing was marked unstable; Continue carries on." + also);
                else if (_stop) Say("Stopped. Progress is saved: Continue picks up where it stopped." + also);
                else if (_plan.Any(p => p.ColdDue || p.Todo)) Say("Scan ended with voltages still open (cold check kept failing). Continue carries on." + also);
                else Say(left == null ? "Scan finished, cold check included. Curve is back to stock; pick a result below and apply it."
                                      : "Scan finished, cold check included. " + left);
            }
            catch (Exception ex)
            {
                // Not a verdict on the clock: close the open journal step so the next start doesn't read it as a crash.
                try { ScanPoint c = Current; _journal.Write("STOP", c != null ? c.VoltageMv : 0, CurrentMhz, "scan error: " + ex.Message); if (c != null) Search.Apply(c, "STOP", 0, 0); } catch { }
                Say("Scan error: " + ex.Message + " Nothing was marked unstable.");
            }
            finally
            {
                try { if (!DryRun && owned) NvCurve.ResetToStock(); } catch { }
                try { CloseLoads(); } catch { }
                try { if (_nvml != null) _nvml.Dispose(); } catch { }
                if (owned) { try { gate.ReleaseMutex(); } catch { } }
                if (gate != null) gate.Dispose();
                Current = null; CurrentMhz = 0; StepKind = "";
                _running = false;
                Changed_();
            }
        }

        /// <summary>Stock curve, read back. Null = it is stock (or could not be read: no claim either way); else what to
        /// tell the user.</summary>
        private static string PutBack()
        {
            bool ok = NvCurve.ResetToStock();
            string err = NvCurve.LastError;
            List<CurvePoint> now = NvCurve.Read();
            bool edited = now != null && now.Any(p => p.OffsetMhz != 0);
            if (edited || (!ok && now == null)) return "The curve could NOT be put back to stock (" + err + "): press Reset to stock.";
            if (Nvml.LockLeft) return "The curve is back to stock, but the GPU clock cap of the last test could not be removed: press Reset to stock, or restart the PC.";
            return null;
        }

        /// <summary>Searches one voltage point. Returns false if the scan must end (stopped or aborted).</summary>
        private bool SearchPoint(ScanPoint sp, int hint)
        {
            while (!_stop)
            {
                NextStep n = Search.Next(sp, hint, _maxAbove, _minMhz, CoarseMhz, MaxBelowMhz, Smart.ProvenBelow(_plan, sp));
                if (n.Kind == "DONE" || n.Kind == "SKIP") { Record(sp, n.Kind, n.Mhz, n.Note, 0); Changed_(); return true; }
                StepResult r = Step(sp, n.Mhz, n.Kind == "CONFIRM" ? ConfirmSeconds : StepSeconds, n.Kind);
                if (r == StepResult.Stopped || r == StepResult.Abort) return false;
                Changed_();
            }
            return false;
        }

        private void Record(ScanPoint sp, string kind, int mhz, string note, int liveMv)
        {
            _journal.Write(kind, sp.VoltageMv, mhz, note);
            if (kind == "FAIL") { _failed++; _failAt = Mono.Now; string what = note.Replace(Gl.LostText, "the GPU crashed"); _failText = "ERROR at " + mhz + " MHz: " + what; _last = mhz + " MHz @ " + sp.VoltageMv + " mV FAILED: " + what; StepEnds = DateTime.MinValue; }   // this step is over
            Search.Apply(sp, kind, mhz, liveMv, kind == "PASS" ? _liveMhz : 0);
        }

        private StepResult AbortScan(ScanPoint sp, int f, string why)
        {
            _abort = why; _stop = true;
            Record(sp, "STOP", f, "scan stopped, no result: " + why, 0);
            return StepResult.Abort;
        }

        /// <summary>One stress step at (V, f), repeated when it was interrupted by something that says nothing about the clock.</summary>
        private StepResult Step(ScanPoint sp, int f, int seconds, string kind)
        {
            int odd = 0, jumps = 0, hots = 0, ranAt = 0;   // ranAt: the higher voltage the GPU stayed at, when that is the limit
            while (true)
            {
                string why; int liveMv;
                Outcome o = RunStep(sp, f, seconds, kind, out why, out liveMv);
                switch (o)
                {
                    case Outcome.Pass:
                        _last = f + " MHz @ " + sp.VoltageMv + " mV " + (kind == "CONFIRM" ? "confirmed" : "passed"); Record(sp, "PASS", f, why, liveMv); return StepResult.Pass;
                    case Outcome.Limit:
                        _last = f + " MHz @ " + sp.VoltageMv + " mV: the GPU does not get there (a limit, no error)"; Record(sp, "LIMIT", f, why, ranAt);
                        Say(string.Format("{0} MHz @ {1} mV: {2}. That's a limit, not a crash.", f, sp.VoltageMv, why));
                        return StepResult.Limit;
                    case Outcome.Stopped:
                        Record(sp, "STOP", f, why, 0); return StepResult.Stopped;
                    case Outcome.Abort:
                        return AbortScan(sp, f, why);
                    case Outcome.VoltJump:
                        // The GPU ran this clock at a higher voltage than the one under test. Seen when it is hot: it
                        // then shaves clock off every voltage and climbs to reach the asked clock. Also seen at 75 °C
                        // (issue 4), where the points of the flat part had drifted one clock step apart: the GPU goes to
                        // the fastest of them. The clock is held at the asked one from the first try (RunStep; until 0.3.9 only
                        // on the repeat), which takes the reason to climb away; a card that refuses the cap still gets here. So
                        // cool down and repeat. Not a crash and,
                        // at or below a confirmed clock, not a limit either: cool down and repeat. Above the confirmed
                        // clock, twice in a row (once after cooling) = this voltage's edge.
                        jumps++;
                        if (f > sp.ConfirmedMhz && jumps >= 2) { ranAt = liveMv; o = Outcome.Limit; goto case Outcome.Limit; }
                        if (jumps >= 3) return AbortScan(sp, f, "the GPU keeps running above the tested voltage even after cooling (" + why + ").");
                        { int goal = CoolTrack.JumpGoal(ResumeAtC, _stepMaxC);
                        Record(sp, "PAUSE", f, why + ", cooling from " + _stepMaxC + " to " + goal + " C, step repeats", 0);
                        if (!CoolDown(goal, true)) { Record(sp, "STOP", f, "stopped by user", 0); return StepResult.Stopped; } }
                        continue;
                    case Outcome.Hot:
                        // A GPU that reaches its thermal limit in every attempt would pause and repeat forever.
                        if (++hots >= 3) return AbortScan(sp, f, "the GPU gets too hot to finish a test (" + why + ", three times in a row). Give it more cooling (fans at maximum, laptop raised) and press Continue.");
                        Record(sp, "PAUSE", f, why + ", cooling, step repeats", 0);
                        if (!CoolDown(ResumeAtC, false)) { Record(sp, "STOP", f, "stopped by user", 0); return StepResult.Stopped; }
                        continue;
                    case Outcome.Dropped:
                        // The curve went back to stock while CUDA kept computing correctly: not a driver reset, so
                        // something else rewrote it (another tuning tool, a power-mode switch).
                        if (++odd >= 2) return AbortScan(sp, f, "something else keeps changing the curve or the memory clock (another tuning tool or a mode switch?).");
                        if (!DryRun && !MemoryAtStock()) return AbortScan(sp, f, "another tool changed the memory clock and it can't be put back to stock: " + NvCurve.LastError + ".");
                        Record(sp, "PAUSE", f, why + ", step repeats", 0);
                        continue;
                    case Outcome.NoVolt:
                        // The clock ran, but at which voltage is unknown, and a hot GPU often runs 30-45 mV above the
                        // row: the pass would be stored as proof at the PLANNED voltage. Never a result: repeat once,
                        // then stop without one (audit FB-05).
                        if (++odd >= 2) return AbortScan(sp, f, "the GPU voltage could not be read during the test, twice in a row.");
                        Record(sp, "PAUSE", f, why + ", step repeats", 0);
                        continue;
                    case Outcome.Cold:
                        // Far below the clock under test: the GPU fell back to its low-power clock (it does that for
                        // ~20 s after a load starts). Says nothing about this clock: warm up again and repeat.
                        if (++odd >= 2) return AbortScan(sp, f, "the GPU keeps dropping to a low-power clock under full load (" + why + ").");
                        Record(sp, "PAUSE", f, why + ", loads restarted, step repeats", 0);
                        if (!DryRun) NvCurve.ResetToStock();
                        { string e = RestartLoads(); if (e != null) return AbortScan(sp, f, e); }
                        continue;
                    case Outcome.Stall:
                        if (++odd < 2)
                        {
                            Record(sp, "PAUSE", f, why + ", loads restarted, step repeats", 0);
                            if (!DryRun) NvCurve.ResetToStock();
                            string e = RestartLoads();
                            if (e != null) return AbortScan(sp, f, e);
                            continue;
                        }
                        why = "3D load froze twice at this clock"; goto case Outcome.FailRestart;
                    case Outcome.FailRestart:
                    case Outcome.Fail:
                        Record(sp, "FAIL", f, why, 0);
                        Say(string.Format("{0} MHz @ {1} mV failed ({2}). Recovering…", f, sp.VoltageMv, why));
                        if (!DryRun) NvCurve.ResetToStock();
                        if (o != Outcome.Fail)
                        {
                            // The result is already written; if the loads don't come back the scan stops cleanly.
                            string e = RestartLoads();
                            if (e != null) { _abort = e; _stop = true; return StepResult.Abort; }
                        }
                        else if (!LoadsAlive(DryRun ? 1 : 5))
                        {
                            // A wrong result is often followed by a driver reset a second or two later. Found here, on
                            // the stock curve, it is not blamed on the next clock (audit FB-04).
                            string e = RestartLoads();
                            if (e != null) { _abort = e; _stop = true; return StepResult.Abort; }
                        }
                        return StepResult.Fail;
                }
            }
        }

        private Outcome RunStep(ScanPoint sp, int f, int seconds, string kind, out string why, out int liveMv)
        {
            why = ""; liveMv = 0; _stepMaxC = 0;
            Current = sp; CurrentMhz = f; StepKind = kind;
            Changed_();
            // The TEST / CONFIRM line is written just before the clock under test goes on the GPU, not here: a crash
            // during the stock-curve reset / warm-up below would otherwise be blamed on a clock that never ran (audit N-01).

            // Loads (and the CUDA reference result) must come up on the stock curve, never on the clock under test.
            if (!DryRun)
            {
                if (!NvCurve.ResetToStock()) { why = "can't write the curve: " + NvCurve.LastError + "."; return Outcome.Abort; }
                Thread.Sleep(300);
                // Stock clocks move ~20 MHz with temperature: offsets are worked out from what the curve is right now.
                List<CurvePoint> fresh = NvCurve.Read();
                if (fresh != null && fresh.Count > 0 && fresh.All(p => p.OffsetMhz == 0)) _stock = Smart.Lift(fresh, StockRef.Load(), TypicalMv, TypicalMhz);
            }
            // A CUDA worker that died since the last check (a driver reset after the previous step) too: Start() below
            // would wipe its error and the first launch of THIS clock would take the blame (audit FB-04).
            if (LoadsGone())
            {
                string e = OpenLoads(true);
                if (e != null) { why = e; return Outcome.Abort; }
            }

            int probe = -1, probeWant = 0;
            var set = new Dictionary<int, int>();   // the offsets as the driver took them: anything else later came from outside
            bool capped = false;
            if (!DryRun)
            {
                Dictionary<int, int> offsets = Smart.Flatten(_stock, sp.VoltageMv, f, _plan, 0);
                CurvePoint anchor = Smart.Anchor(_stock, sp.VoltageMv);
                if (anchor == null || offsets.Count == 0) { why = "no curve point at " + sp.VoltageMv + " mV."; return Outcome.Abort; }
                bool cap = Smart.Clamp(offsets, _rmin, _rmax); capped = cap;
                Record(sp, kind, f, "", 0);   // write-ahead: from here on a crash counts against f
                if (!NvCurve.WriteOffsets(offsets, true)) { why = "can't write the curve: " + NvCurve.LastError + "."; return Outcome.Abort; }
                string capErr;
                if (cap && !Nvml.LockMaxClock(f, out capErr)) { NvCurve.ResetToStock(); why = capErr + "."; return Outcome.Abort; }
                foreach (KeyValuePair<int, int> kv in offsets) if (Math.Abs(kv.Value) > Math.Abs(probeWant)) { probe = kv.Key; probeWant = kv.Value; }
                List<CurvePoint> back = NvCurve.Read();
                CurvePoint a = back == null ? null : back.FirstOrDefault(p => p.Slot == anchor.Slot);
                if (a == null) { why = "can't read the curve back: " + NvCurve.LastError + "."; return Outcome.Abort; }
                if (Math.Abs(a.OffsetMhz - offsets[anchor.Slot]) > 1)
                {
                    why = string.Format("the driver did not accept the offset (asked {0:+0;-0}, got {1:+0;-0} MHz)", offsets[anchor.Slot], a.OffsetMhz);
                    return Outcome.Limit;
                }
                if (!cap) CurveApply.Cap(back, sp.VoltageMv, f, false, out capErr);   // see the voltage jump in Step; the next reset to stock removes it
                foreach (CurvePoint p in back) set[p.Slot] = p.OffsetMhz;
            }
            else Record(sp, kind, f, "dry run", 0);

            _cuda.ClearMismatches();
            if (!_cuda.Running) _cuda.Start();
            _fill.NewStep(f - ReachToleranceMhz); SetLoad(1.0);

            var volts = new List<int>(); var clocks = new List<int>(); var loads = new List<int>(); var watts = new List<double>(); var fills = new List<double>();
            bool pulse = kind == "CONFIRM" && seconds >= 60;   // confirm run: 7 s full / 3 s light, so load steps are tested too
            long glFrames = _gl.Frames, launches = Interlocked.Read(ref _cuda.Launches);
            DateTime start = Mono.Now, glMoved = start, cudaMoved = start;
            int extra = kind == "CONFIRM" && !DryRun ? HeavySeconds : 0; bool sliding = false;   // HeavySeconds
            StepEnds = start.AddSeconds(seconds + extra);
            int tick = 0; ulong reasons = 0; int over = 0; bool again = false;
            // more readings than this above the tested voltage and the step's median is sure to be: no need to run it out
            int overMax = (int)(seconds * (pulse ? 0.6 : 1.0)) + 2;
            while (Mono.Now < StepEnds)
            {
                if (_stop) { why = "stopped by user"; return Outcome.Stopped; }
                Thread.Sleep(500); tick++;
                DateTime now = Mono.Now;
                double t = (now - start).TotalSeconds;
                bool settled = t > 4;
                bool fullNow = true;
                if (extra > 0 && t >= seconds)
                {
                    // only for a clock that was reached: anything else is judged below without it
                    if (!sliding && (clocks.Count < 4 || Profile.Median(clocks) < f - ReachToleranceMhz)) break;
                    sliding = true; settled = false;   // its readings are not the clock's: they don't count
                    _fill.Heavier((t - seconds) / (extra * 0.8)); SetLoad(1.0);
                }
                else if (pulse) { double ph = t % 10; fullNow = ph < 7; SetLoad(fullNow ? 1.0 : 0.35); settled = t > 4 && ph >= 1.5 && ph < 7; }

                Sample s = _nvml.Read(); s.VoltageMv = NvCurve.VoltageMv(); Live = s;
                _stepMaxC = Math.Max(_stepMaxC, s.TempC);
                if (settled)
                {
                    if (s.VoltageMv > 0) volts.Add(s.VoltageMv); if (s.CoreMhz > 0) clocks.Add(s.CoreMhz); if (s.LoadPct >= 0) loads.Add(s.LoadPct); reasons |= s.Reasons;
                    if (s.PowerW > 0) watts.Add(s.PowerW); fills.Add(_fill.Fill);
                }
                // as much heavy load as this voltage meets at this clock (the light 3 s of a confirm's pulse don't judge it)
                if (!sliding && fullNow && !(pulse && t % 10 < 1.5) && !DryRun && _fill.Tick(s, PauseAtC))
                {
                    SetLoad(1.0);
                    // the load was too heavy to reach this clock at all: the step's full time counts from the lighter one
                    // (at most 7 times, the share is at its lowest then). A wrong result still counts, whatever the load was.
                    if (_fill.StartOver)
                    {
                        volts.Clear(); clocks.Clear(); loads.Clear(); watts.Clear(); fills.Clear(); reasons = 0; over = 0;
                        start = now; StepEnds = start.AddSeconds(seconds + extra);
                    }
                }

                if (_cuda.LastCudaError != null) { why = "driver/CUDA error: " + _cuda.LastCudaError; return Outcome.FailRestart; }
                if (Interlocked.Read(ref _cuda.Mismatches) > 0) { why = "wrong calculation result" + (sliding ? " under a heavier load (" + s.CoreMhz + " MHz at " + s.VoltageMv + " mV)" : ""); return Outcome.Fail; }
                if (BadPicture(ref why)) return Outcome.Fail;
                if (_gl.Crashed) { why = Gl.LostText; return Outcome.FailRestart; }
                if (_gl.Error != null) { why = "the 3D load failed: " + _gl.Error + "."; return Outcome.Abort; }
                if (_gl.Closed)
                {
                    if (_gl.ClosedByUser) { _stop = true; why = "load window closed"; return Outcome.Stopped; }
                    why = "3D load stopped"; return Outcome.Stall;
                }

                long l = Interlocked.Read(ref _cuda.Launches); if (l != launches) { launches = l; cudaMoved = now; }
                long fr = _gl.Frames; if (fr != glFrames) { glFrames = fr; glMoved = now; }
                if ((now - cudaMoved).TotalSeconds > 8) { why = "GPU stopped responding"; return Outcome.FailRestart; }
                if ((now - glMoved).TotalSeconds > 8) { why = "3D load froze"; return Outcome.Stall; }

                if (!DryRun && probe >= 0 && tick % 10 == 0)
                {
                    List<CurvePoint> cur = NvCurve.Read();
                    CurvePoint p = cur == null ? null : cur.FirstOrDefault(q => q.Slot == probe);
                    if (p != null && p.OffsetMhz != 0 && (why = OutsideChange(cur, set)) != null) return Outcome.Dropped;
                    if (p != null && p.OffsetMhz == 0)
                    {
                        // A driver reset (TDR) drops the curve AND kills the CUDA context; give that a moment to show.
                        Thread.Sleep(1500);
                        if (_cuda.LastCudaError != null || Interlocked.Read(ref _cuda.Mismatches) > 0) { why = "driver reset (curve dropped)"; return Outcome.FailRestart; }
                        why = "curve was reset from outside"; return Outcome.Dropped;
                    }
                }
                if (sliding && s.TempC >= PauseAtC - LoadFill.HotMarginC) break;   // the clock itself has passed: heat ends the extra, not the step
                if (s.TempC >= PauseAtC) { why = "too hot (" + s.TempC + " C)"; return Outcome.Hot; }
                if (settled && !DryRun && s.VoltageMv > sp.VoltageMv + VoltSlackMv && ++over > overMax && Profile.Median(clocks) >= f - ReachToleranceMhz) break;   // judged below, like a full step
                // The clock slipped, the load was eased and the clock came back, but only late in the step: the readings of before would
                // call a limit that is none (RTX 5070, 860 mV: 2655 MHz asked, 15 s at 2617 under the full load, then 2625). One new start.
                if (!again && !DryRun && kind == "TEST" && (StepEnds - now).TotalSeconds < 1 && clocks.Count >= 20
                    && Profile.Median(clocks) < f - ReachToleranceMhz && Profile.Median(clocks.Skip(clocks.Count - 10).ToList()) >= f - ReachToleranceMhz)
                {
                    again = true; volts.Clear(); clocks.Clear(); loads.Clear(); watts.Clear(); fills.Clear(); reasons = 0; over = 0;
                    start = now; StepEnds = start.AddSeconds(seconds);
                }
                if (tick % 2 == 0) Changed_();
            }
            _fill.Back(); SetLoad(1.0);
            { Outcome late = TailCheck(out why); if (late != Outcome.Pass) return late; }

            liveMv = Profile.Median(volts);
            int liveMhz = _liveMhz = Profile.Median(clocks), load = Profile.Median(loads);
            // With a clock cap, the top of the curve sits above the clock under test: running above it means the cap
            // did not hold and the GPU was not at this voltage. Says nothing about stability: stop instead of recording.
            if (capped && !DryRun && clocks.Count >= 4 && liveMhz > f + ReachToleranceMhz)
            { why = string.Format("the GPU clock cap did not hold (ran {0} MHz, cap {1} MHz)", liveMhz, f); return Outcome.Abort; }
            why = string.Format("live {0} mV {1} MHz {2}%", liveMv, liveMhz, load);
            if (kind == "CONFIRM" && fills.Count > 0) sp.LoadShare = Profile.MedianD(fills);
            // the load the step ran (after the parts the journal reads): watts and the heavy share, for the reports
            if (watts.Count > 0) why += string.Format(System.Globalization.CultureInfo.InvariantCulture, " {0:F0} W {1} {2:F0}%", Profile.MedianD(watts), Profile.MedianD(fills) < 0 ? "light" : "heavy", 100 * Math.Abs(Profile.MedianD(fills)));
            if (DryRun)
            {
                // Simulated limits so the whole search / confirm / journal path runs: stable up to stock +100, not
                // reachable from stock +200.
                if (f >= sp.StockMhz + 200) { why = "dry run: not reached"; return Outcome.Limit; }
                if (f > sp.StockMhz + 100) { why = "dry run: simulated failure"; return Outcome.Fail; }
                return Outcome.Pass;
            }
            // A pass only counts if the GPU really ran this clock under real load for the step.
            if (clocks.Count < 4) { why = "the GPU clock could not be read during the test."; return Outcome.Abort; }
            if (loads.Count > 0 && load < 60) { why = "the test only loaded the GPU to " + load + "% (another app in the way, or, on a laptop, the screen is not driven by the NVIDIA GPU?)."; return Outcome.Abort; }
            if (liveMhz < f - ColdBelowMhz) { why = string.Format("GPU ran only {0} MHz", liveMhz); return Outcome.Cold; }
            if (liveMhz < f - ReachToleranceMhz)
            {
                string held = Nvml.ReasonText(reasons & ~0x401UL);
                why = string.Format("GPU only reached {0} MHz at {1} mV{2}", liveMhz, liveMv, held == "none" ? "" : " (held back by " + held + ")");
                return Outcome.Limit;
            }
            // No voltage reading to judge by: no result (audit FB-05, see Step).
            if (volts.Count < 4) { why = "the GPU voltage could not be read during the test"; return Outcome.NoVolt; }
            // Above the tested voltage the step tests another point of the curve, not this one: stop climbing here.
            if (liveMv > sp.VoltageMv + VoltSlackMv)
            {
                why = string.Format("GPU ran at {0} mV instead of {1} mV", liveMv, sp.VoltageMv);
                return Outcome.VoltJump;
            }
            return Outcome.Pass;
        }

        // ----- cold check -----
        // A hot GPU runs up to two clock bins under its curve (ReachToleranceMhz), so a hot pass can prove a little less
        // than the clock it was asked for. A game started on a cool GPU runs the full clock. So at the end of the scan,
        // per voltage: cool down with the loads idling (the CUDA reference stays the stock one, and the GPU stays awake,
        // no 20 s low-clock start), then a short burst at the found clock: light load first (low power, so the GPU
        // really reaches the full clock), then full load. Pass = zero wrong results AND the measured clock was the found
        // clock itself or, on a GPU that stays under its curve even cool, at least what the confirm run really ran
        // (Search.ColdPassed). Slower than that even cool = inconclusive (written as such), never a fail.

        /// <summary>False if the scan must end (stopped / aborted).</summary>
        private bool ColdPhase()
        {
            foreach (ScanPoint sp in _plan.Where(p => p.ColdDue).OrderBy(p => p.VoltageMv).ToList())
            {
                if (_stop) return false;
                Current = sp; Changed_();
                int tries = 0, stalls = 0;
                while (true)
                {
                    if (!ColdWait()) { Record(sp, "STOP", sp.StableMhz, "stopped by user", 0); return false; }
                    string why, seen; int reached, need = Search.ColdNeedMhz(sp); double held, heldHot;
                    Outcome o = ColdBurst(sp, sp.StableMhz, need, out why, out reached, out held, out heldHot, out seen);
                    if (o == Outcome.Pass)
                    {
                        bool full = held >= Search.ColdHoldSeconds, got = Search.ColdPassed(sp.StableMhz, reached, held, heldHot, tries > 0);
                        string hs = (full ? held : heldHot).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s";
                        string at = need < sp.StableMhz ? "at the " + need + " MHz of the hot test or more" : "at the clock";
                        string from = (_coldStartC > 0 ? ", started at " + _coldStartC + " °C, goal " + _coldGoalC + " °C" : "") + seen;
                        if (!got && ++tries < 2) { Record(sp, "PAUSE", sp.StableMhz, "cold: only " + hs + " " + at + " (max " + reached + " MHz" + from + "), repeating", 0); continue; }
                        Record(sp, got ? "COLDOK" : "COLDNH", sp.StableMhz, full ? "cold: ran " + sp.StableMhz + " MHz for " + hs + " without errors" + from
                            : got ? "cold: ran " + hs + " " + at + " without errors (max " + reached + " MHz" + from + ")" : "cold: only " + hs + " " + at + " (max " + reached + " MHz" + from + ")", 0);
                        break;
                    }
                    if (o == Outcome.Stopped) { Record(sp, "STOP", sp.StableMhz, why, 0); return false; }
                    if (o == Outcome.Abort) { AbortScan(sp, sp.StableMhz, why); return false; }
                    if (o == Outcome.Dropped)
                    {
                        if (++tries >= 2) { AbortScan(sp, sp.StableMhz, "something else keeps changing the curve or the memory clock (another tuning tool or a mode switch?)."); return false; }
                        if (!DryRun && !MemoryAtStock()) { AbortScan(sp, sp.StableMhz, "another tool changed the memory clock and it can't be put back to stock: " + NvCurve.LastError + "."); return false; }
                        Record(sp, "PAUSE", sp.StableMhz, why + ", cold check repeats", 0); continue;
                    }
                    // One stall (the 3D window froze, e.g. a desktop hiccup) says nothing about the clock: restart the
                    // loads and repeat, as a hot step does. Only a second one in a row counts as a fail (audit N-09).
                    if (o == Outcome.Stall && ++stalls < 2)
                    {
                        Record(sp, "PAUSE", sp.StableMhz, why + ", loads restarted, cold check repeats", 0);
                        if (!DryRun) NvCurve.ResetToStock();
                        string re = RestartLoads(); if (re != null) { AbortScan(sp, sp.StableMhz, re); return false; }
                        continue;
                    }
                    if (o == Outcome.Stall) why = "3D load froze twice at this clock";
                    // Fail / FailRestart / second Stall: unstable on a cool GPU
                    int f = sp.StableMhz;
                    Record(sp, "FAIL", f, "cold: " + why);
                    Say(string.Format("Cold check: {0} MHz @ {1} mV failed on a cool GPU ({2}). That voltage gets searched again below it.", f, sp.VoltageMv, why));
                    if (!DryRun) NvCurve.ResetToStock();
                    string e = RestartLoads(); if (e != null) { _abort = e; _stop = true; return false; }
                    break;
                }
                Changed_();
            }
            Current = null;
            return true;
        }

        private void Record(ScanPoint sp, string kind, int mhz, string note) { Record(sp, kind, mhz, note, 0); }
        private int _coldStartC, _coldGoalC, _coldReadC;   // GPU temperature when the current cold burst began, the cool-down goal (journal note only), the last good reading while cooling

        // ----- game clocks: what the finished curves really run at -----
        /// <summary>Puts stock and each recommended curve on the GPU, as Apply does, and runs a light and a heavy load on it. It is also
        /// the only time the exact curve the user gets runs in the scan: an error here is that voltage's FAIL and it is searched again
        /// lower. Anything else that goes wrong (heat, another tool) only leaves the numbers out. False = the scan must end.</summary>
        private bool GamePhase()
        {
            if (Usual.Mhz <= 0) return true;
            Dictionary<string, GameClocks> have = _journal.Games(); bool first = true;
            foreach (Smart.Pick p in GameClocks.Missing(Smart.Picks(_plan, Usual, MarginMhz), have, MarginMhz, Usual.Mhz))
            {
                ScanPoint row = p == null ? null : Smart.ProofRow(_plan, p);
                if (p != null && row == null) continue;
                for (int tries = 0; ; tries++)
                {
                    if (_stop) return false;
                    if (LoadsGone()) { if (!DryRun) NvCurve.ResetToStock(); string e = OpenLoads(true); if (e != null) { _abort = e; _stop = true; return false; } }
                    GameClocks g; string why;
                    Outcome o = GameRun(p, row, first, out g, out why);
                    if (!DryRun) NvCurve.ResetToStock();
                    if (o == Outcome.Pass)
                    {
                        string note = g.Note(p, MarginMhz, Usual.Mhz);
                        if (row != null) Record(row, "GAME", p.Mhz, note); else _journal.Write("GAME", 0, 0, note);
                        have = new Dictionary<string, GameClocks>(have); have[GameClocks.Key(p, MarginMhz, Usual.Mhz)] = g;
                        try { var h = Measured; if (h != null) h(have); } catch { }
                        first = false; break;
                    }
                    if (o == Outcome.Fail || o == Outcome.FailRestart)
                    {
                        if (row == null) { _abort = "the GPU made an error on its stock curve (" + why + "). Its results can't be trusted: check the cooling and the driver, then scan again."; _stop = true; return false; }
                        Record(row, "FAIL", p.Mhz, why + " with the finished curve");
                        Say(string.Format("{0} MHz @ {1} mV failed as a finished curve ({2}). That voltage is searched again…", p.Mhz, p.Mv, why));
                        return true;
                    }
                    if (row != null) Record(row, o == Outcome.Stopped ? "STOP" : "PAUSE", p.Mhz, why);
                    if (o == Outcome.Stopped) return false;
                    if (o == Outcome.Abort || tries >= 1) { Say("Game clocks not measured: " + why + ". The results stand without them."); return true; }
                    if (o == Outcome.Hot) { if (!CoolDown(ResumeAtC, false)) return false; }
                    else { string e = RestartLoads(); if (e != null) { _abort = e; _stop = true; return false; } }
                    first = true;
                }
            }
            return true;
        }

        private const int GameSettle = 7, GameRead = 10, GameWarm = 15;   // seconds; the first run starts on a GPU still cool from the cold check

        private Outcome GameRun(Smart.Pick p, ScanPoint row, bool warm, out GameClocks g, out string why)
        {
            g = new GameClocks(); why = "";
            Current = null; CurrentMhz = 0; StepKind = "GAME";
            string name = p == null ? "stock" : p.Mhz + " MHz @ " + p.Mv + " mV";
            var set = new Dictionary<int, int>();   // as in RunStep
            if (row != null) Record(row, "RUN", p.Mhz, "the finished curve " + name);   // write-ahead: a crash counts against this clock
            if (DryRun)
            {
                int top = p == null ? Usual.Mhz : p.Mhz, at = p == null ? Usual.Mv : p.Mv; StepText = name; Thread.Sleep(500);
                g.LightMhz = top - 15; g.LightMv = at; g.LightW = 100; g.HeavyMhz = top - 90; g.HeavyMv = at - 30; g.HeavyW = 120; return Outcome.Pass;
            }
            if (p == null) { if (!NvCurve.ResetToStock()) { why = "can't write the curve: " + NvCurve.LastError; return Outcome.Abort; } }
            else
            {
                string problem;
                if (!CurveApply.Write(new SavedCurve { Mv = p.Mv, Mhz = p.Mhz, Margin = MarginMhz }, _plan, out problem)) { why = problem; return Outcome.Abort; }
                List<CurvePoint> back = NvCurve.Read();
                if (back != null) foreach (CurvePoint c in back) set[c.Slot] = c.OffsetMhz;
            }
            _cuda.ClearMismatches();
            if (!_cuda.Running) _cuda.Start();
            for (int half = 0; half < 2; half++)
            {
                bool light = half == 0;
                _fill.Reset(0, light ? LoadFill.Min : 0); SetLoad(1.0);
                if (light) _cuda.Duty = 0.05;   // nearly the 3D load alone, as in the profile; the check still looks in twice a second
                // Desktop: the profile's full load. The check alone drew 198 W at stock on an RTX 5070, a heavy game 260-270 W, this 279 W. Laptops
                // keep the check: a heavy game sat at the same clocks there (GameClocks).
                else if (!GlLoad.UseFlat && !_gl.Fallback) { _cuda.Duty = 0.05; _gl.Extra = SceneLoadForm.AsGame; _gl.Intensity = 1; }
                int settle = GameSettle + (light && warm ? GameWarm : 0), tick = 0;
                var mhz = new List<int>(); var mv = new List<int>(); var w = new List<double>();
                long glFrames = _gl.Frames, launches = Interlocked.Read(ref _cuda.Launches);
                DateTime start = Mono.Now, glMoved = start, cudaMoved = start;
                StepEnds = start.AddSeconds(settle + GameRead); StepText = name + (light ? ", light load" : ", heavy load");
                while (Mono.Now < StepEnds)
                {
                    if (_stop) { why = "stopped by user"; return Outcome.Stopped; }
                    Thread.Sleep(500); DateTime now = Mono.Now;
                    Sample s = _nvml.Read(); s.VoltageMv = NvCurve.VoltageMv(); Live = s;
                    if ((now - start).TotalSeconds > settle) { if (s.CoreMhz > 0) mhz.Add(s.CoreMhz); if (s.VoltageMv > 0) mv.Add(s.VoltageMv); if (s.PowerW > 0) w.Add(s.PowerW); }
                    if (_cuda.LastCudaError != null) { why = "driver/CUDA error: " + _cuda.LastCudaError; return Outcome.FailRestart; }
                    if (Interlocked.Read(ref _cuda.Mismatches) > 0) { why = "wrong calculation result (" + s.CoreMhz + " MHz at " + s.VoltageMv + " mV)"; return Outcome.Fail; }
                    if (BadPicture(ref why)) return Outcome.Fail;
                    if (_gl.Closed && _gl.ClosedByUser) { _stop = true; why = "load window closed"; return Outcome.Stopped; }
                    if (_gl.Crashed) { why = Gl.LostText; return Outcome.FailRestart; }
                    if (_gl.Error != null || _gl.Closed) { why = "3D load stopped"; return Outcome.Stall; }
                    long l = Interlocked.Read(ref _cuda.Launches); if (l != launches) { launches = l; cudaMoved = now; }
                    long fr = _gl.Frames; if (fr != glFrames) { glFrames = fr; glMoved = now; }
                    if ((now - cudaMoved).TotalSeconds > 8) { why = "GPU stopped responding"; return Outcome.FailRestart; }
                    if ((now - glMoved).TotalSeconds > 8) { why = "3D load froze"; return Outcome.Stall; }
                    if (s.TempC >= PauseAtC) { why = "too hot (" + s.TempC + " C)"; return Outcome.Hot; }
                    if (set.Count > 0 && ++tick % 6 == 0)
                    {
                        List<CurvePoint> cur = NvCurve.Read();
                        if (cur != null && cur.All(c => c.OffsetMhz == 0) && set.Values.Any(v => v != 0))
                        {
                            Thread.Sleep(1500);   // a driver reset kills the CUDA context too: give that a moment to show
                            if (_cuda.LastCudaError != null || Interlocked.Read(ref _cuda.Mismatches) > 0) { why = "driver reset (curve dropped)"; return Outcome.FailRestart; }
                            why = "curve was reset from outside"; return Outcome.Dropped;
                        }
                        if (cur != null && (why = OutsideChange(cur, set) ?? "") != "") return Outcome.Dropped;
                    }
                    if (tick % 2 == 0) Changed_();
                }
                { Outcome late = TailCheck(out why); if (late != Outcome.Pass) return late; }
                if (mhz.Count < 8 || mv.Count < 8 || w.Count < 8) { why = "the clock, voltage or power could not be read"; return Outcome.Abort; }
                int m = Profile.Median(mhz), v2 = Profile.Median(mv), watts = (int)Math.Round(Profile.MedianD(w));
                if (light) { g.LightMhz = m; g.LightMv = v2; g.LightW = watts; } else { g.HeavyMhz = m; g.HeavyMv = v2; g.HeavyW = watts; }
            }
            return Outcome.Pass;
        }

        /// <summary>Stock curve, loads paused, until the GPU is about as cool as at idle, or stops cooling for 45 s, or
        /// ColdMaxWaitSeconds pass. False = stopped.</summary>
        private bool ColdWait()
        {
            if (!DryRun) NvCurve.ResetToStock();
            if (LoadsGone()) { string e = OpenLoads(true); if (e != null) { _abort = e; _stop = true; return false; } }
            SetLoad(0);
            StepKind = "COLDWAIT"; StepEnds = DateTime.MinValue;
            if (DryRun) { Thread.Sleep(1500); return !_stop; }
            int seen = CoolTrack.Coolest(Mono.Now);
            int target = CoolTrack.Goal(IdleTempC, seen, ResumeAtC);
            _coldGoalC = target;
            DateTime start = Mono.Now, lastDrop = start; int best = int.MaxValue;
            _coldReadC = 0;
            while (!_stop)
            {
                Sample s = _nvml.Read(); s.VoltageMv = NvCurve.VoltageMv(); Live = s;
                if (_gl.Closed && _gl.ClosedByUser) { _stop = true; break; }
                // A failed read (0 °C, e.g. right after a driver reset) is no reading: it must not end the wait at once
                // and send the burst onto a hot GPU. The time limits below still end the wait. It doesn't replace the
                // last good reading as the cold burst's start temperature (audit F-25).
                bool read = s.TempC > 0;
                if (read) _coldReadC = s.TempC;
                if (read && s.TempC < best) { best = s.TempC; lastDrop = Mono.Now; }
                if (read) Say(string.Format("Cold check: letting the GPU cool down, {0} °C (goal {1} °C)…", s.TempC, target));
                if (read && s.TempC <= target) break;
                if ((Mono.Now - lastDrop).TotalSeconds > 45 || (Mono.Now - start).TotalSeconds > ColdMaxWaitSeconds) break;   // as cool as it gets here
                Thread.Sleep(2000);
            }
            return !_stop;
        }

        /// <param name="need">the clock the confirm run really ran (Search.ColdNeedMhz), f = only the full clock counts</param>
        /// <param name="seen">for the journal: voltage, clock and power of the light and the full half, and what held the GPU back</param>
        private Outcome ColdBurst(ScanPoint sp, int f, int need, out string why, out int reached, out double held, out double heldHot, out string seen)
        {
            why = seen = ""; reached = 0; held = heldHot = 0;
            _coldStartC = DryRun ? 0 : _coldReadC;
            Current = sp; CurrentMhz = f; StepKind = "COLD";
            Changed_();
            // The COLD line goes down just before the clock does, like RunStep's (audit F-19): a hang while reading the
            // curve must not turn a proven clock into a FAIL.
            int probe = -1;
            var set = new Dictionary<int, int>();   // as in RunStep
            if (DryRun) Record(sp, "COLD", f, "dry run");
            else
            {
                // offsets from the curve as it is NOW (cool): the same base Apply / reapply-at-logon work from
                List<CurvePoint> fresh = NvCurve.Read();
                if (fresh != null && fresh.Count > 0 && fresh.All(p => p.OffsetMhz == 0)) _stock = Smart.Lift(fresh, StockRef.Load(), TypicalMv, TypicalMhz);
                Dictionary<int, int> offsets = Smart.Flatten(_stock, sp.VoltageMv, f, _plan, 0);
                if (offsets.Count == 0) { why = "no curve point at " + sp.VoltageMv + " mV."; return Outcome.Abort; }
                bool cap = Smart.Clamp(offsets, _rmin, _rmax);
                Record(sp, "COLD", f, "");   // write-ahead: from here on a crash counts against f
                if (!NvCurve.WriteOffsets(offsets, true)) { why = "can't write the curve: " + NvCurve.LastError + "."; return Outcome.Abort; }
                // Pin the clock at f. Without it the driver sat in P4 through the light half (measured: f first reached
                // at +13 s, when full load began), and by then the warming GPU had dropped a bin. Pinned, it runs f from
                // the first second while still cool. If the driver refuses a pin, fall back to the plain cap.
                string capErr;
                if (!Nvml.LockClocks(f, f, out capErr) && cap && !Nvml.LockMaxClock(f, out capErr)) { NvCurve.ResetToStock(); why = capErr + "."; return Outcome.Abort; }
                int want = 0; foreach (KeyValuePair<int, int> kv in offsets) if (Math.Abs(kv.Value) > Math.Abs(want)) { probe = kv.Key; want = kv.Value; }
                List<CurvePoint> back = NvCurve.Read();
                if (back != null) foreach (CurvePoint p in back) set[p.Slot] = p.OffsetMhz;
            }
            _cuda.ClearMismatches();
            if (!_cuda.Running) _cuda.Start();
            _fill.Reset(need - ReachToleranceMhz, sp.LoadShare);   // light half first, then the load share finds its place as in a test step
            int seconds = DryRun ? 3 : ColdBurstSeconds;
            long glFrames = _gl.Frames, launches = Interlocked.Read(ref _cuda.Launches);
            DateTime start = Mono.Now, glMoved = start, cudaMoved = start;
            StepEnds = start.AddSeconds(seconds);
            int tick = 0;
            var light = new List<Sample>(); var heavy = new List<Sample>(); ulong reasons = 0;
            while (Mono.Now < StepEnds)
            {
                if (_stop) { why = "stopped by user"; return Outcome.Stopped; }
                double t = (Mono.Now - start).TotalSeconds;
                SetLoad(t < ColdLightSeconds ? 0.35 : 1.0);
                Thread.Sleep(500); tick++;
                DateTime now = Mono.Now;
                Sample s = _nvml.Read(); s.VoltageMv = NvCurve.VoltageMv(); Live = s;
                // an unknown voltage is not "at this voltage": such a sample counts for nothing (audit FB-05)
                bool voltOk = DryRun || (s.VoltageMv > 0 && s.VoltageMv <= sp.VoltageMv + VoltSlackMv);
                if (t > 2 && s.CoreMhz > reached && voltOk) reached = s.CoreMhz;
                if (voltOk && s.CoreMhz >= f - Search.ColdReachMhz) held += 0.5;   // one sample per 500 ms tick
                if (voltOk && s.CoreMhz >= need - Search.ColdReachMhz) heldHot += 0.5;
                if (t > 2) { (t < ColdLightSeconds ? light : heavy).Add(s); reasons |= s.Reasons; }
                if (t >= ColdLightSeconds + 1 && !DryRun && _fill.Tick(s, PauseAtC)) SetLoad(1.0);
                if (_cuda.LastCudaError != null) { why = "driver/CUDA error: " + _cuda.LastCudaError; return Outcome.FailRestart; }
                if (Interlocked.Read(ref _cuda.Mismatches) > 0) { why = "wrong calculation result"; return Outcome.Fail; }
                if (BadPicture(ref why)) return Outcome.Fail;
                if (_gl.Crashed) { why = Gl.LostText; return Outcome.FailRestart; }
                if (_gl.Error != null) { why = "the 3D load failed: " + _gl.Error + "."; return Outcome.Abort; }
                if (_gl.Closed)
                {
                    if (_gl.ClosedByUser) { _stop = true; why = "load window closed"; return Outcome.Stopped; }
                    why = "3D load stopped"; return Outcome.Stall;
                }
                long l = Interlocked.Read(ref _cuda.Launches); if (l != launches) { launches = l; cudaMoved = now; }
                long fr = _gl.Frames; if (fr != glFrames) { glFrames = fr; glMoved = now; }
                if ((now - cudaMoved).TotalSeconds > 8) { why = "GPU stopped responding"; return Outcome.FailRestart; }
                if ((now - glMoved).TotalSeconds > 8) { why = "3D load froze"; return Outcome.Stall; }
                if (!DryRun && probe >= 0 && tick % 6 == 0)
                {
                    List<CurvePoint> cur = NvCurve.Read();
                    CurvePoint p = cur == null ? null : cur.FirstOrDefault(q => q.Slot == probe);
                    if (p != null && p.OffsetMhz != 0 && (why = OutsideChange(cur, set)) != null) return Outcome.Dropped;
                    if (p != null && p.OffsetMhz == 0)
                    {
                        Thread.Sleep(1500);
                        if (_cuda.LastCudaError != null || Interlocked.Read(ref _cuda.Mismatches) > 0) { why = "driver reset (curve dropped)"; return Outcome.FailRestart; }
                        why = "curve was reset from outside"; return Outcome.Dropped;
                    }
                }
            }
            { Outcome late = TailCheck(out why); if (late != Outcome.Pass) return late; }
            SetLoad(0);
            if (!DryRun) NvCurve.ResetToStock();
            if (DryRun) { reached = f; held = heldHot = seconds; }
            else seen = ", light load " + Typical(light) + ", full load " + Typical(heavy) + ", held back by: " + Nvml.ReasonText(reasons & ~0x401UL);
            return Outcome.Pass;
        }

        /// <summary>Another tool gave the curve other offsets, or set a memory offset (the scan runs the memory at stock): what
        /// changed, or null. A curve reset to 0 is looked at by the callers: that can also be a driver reset.</summary>
        private static string OutsideChange(List<CurvePoint> now, Dictionary<int, int> set)
        {
            if (set.Count > 0 && now.Any(p => { int o; return set.TryGetValue(p.Slot, out o) && Math.Abs(o - p.OffsetMhz) > 1; })) return "curve was changed from outside";
            int mo, mn, mx, bs;
            return NvCurve.MemOffset(out mo, out mn, out mx, out bs) && mo != 0 ? "memory clock was changed from outside (" + mo.ToString("+0;-0") + " MHz)" : null;
        }

        /// <summary>After a step something else cut into: its memory offset off again. False = it can't be put back.</summary>
        private static bool MemoryAtStock()
        {
            int mo, mn, mx, bs;
            return !NvCurve.MemOffset(out mo, out mn, out mx, out bs) || mo == 0 || NvCurve.SetMemOffset(0);
        }

        private static string Typical(List<Sample> l)
        {
            return l.Count == 0 ? "not read" : string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} MHz {1} mV {2:0} W",
                Profile.Median(l.Select(s => s.CoreMhz)), Profile.Median(l.Select(s => s.VoltageMv)), Profile.MedianD(l.Select(s => s.PowerW)));
        }

        private int _liveMhz;    // the clock the last finished step really ran at (the same number its PASS line shows)
        private int _stepMaxC;   // hottest reading of the running step

        /// <summary>Loads closed, stock curve, until the GPU is at goalC. settle: also enough when it stops getting cooler for
        /// 45 s or after 4 minutes (a goal that is wished for, not needed). False = stopped.</summary>
        private bool CoolDown(int goalC, bool settle)
        {
            DateTime began = Mono.Now, lastDrop = began; int best = int.MaxValue;
            if (!DryRun) NvCurve.ResetToStock();
            CloseLoads();   // the next step reopens them (on the stock curve)
            DateTime until = Mono.Now.AddMinutes(10);
            while (!_stop && Mono.Now < until)
            {
                Sample s = _nvml.Read(); Live = s;
                // A failed read (0 °C) is no reading, like in ColdWait: it must not end the cool-down of a hot GPU
                // (audit F-07). The 10 minute limit still ends it.
                bool read = s.TempC > 0;
                if (read) Say("Cooling down: " + s.TempC + " °C (goes on at " + goalC + " °C" + (settle ? ", or when it stops falling; 4 min at most" : "") + ")…");
                if (read && s.TempC <= goalC) break;
                if (read && s.TempC < best) { best = s.TempC; lastDrop = Mono.Now; }
                if (settle && ((Mono.Now - lastDrop).TotalSeconds > 45 || (Mono.Now - began).TotalSeconds > 240)) break;
                Thread.Sleep(2000);
            }
            return !_stop;
        }

        // ----- loads -----
        private bool _pictures = true;   // off once a picture came out wrong on the stock curve too
        /// <summary>The 3D scene drew its fixed picture with wrong pixels. LoadsGone then opens a new window for the next step: the old one's
        /// textures may have lost bits for good and would blame every clock after this one.</summary>
        private bool BadPicture(ref string why)
        {
            if (!_pictures || _gl == null || _gl.WrongPictures == 0) return false;
            why = "wrong pixels in the 3D scene"; return true;
        }
        private bool LoadsGone() { return _cuda == null || _gl == null || _gl.Closed || _gl.Error != null || _cuda.LastCudaError != null || (_pictures && _gl.WrongPictures > 0); }

        /// <summary>
        /// A step's time is up and the clock under test is still on the GPU. The hang checks inside the step need 8 s
        /// without a launch, so a GPU that hung, or a driver that reset, in the last seconds got the step a PASS (a
        /// confirm: a proof) and the NEXT clock the blame (audit FB-04). Before any verdict two more CUDA runs must come
        /// back, checked like all the others.
        /// </summary>
        private Outcome TailCheck(out string why)
        {
            why = "";
            long from = Interlocked.Read(ref _cuda.Launches), pics = _gl.Pictures;
            DateTime start = Mono.Now;
            _gl.CheckNow();
            while (Interlocked.Read(ref _cuda.Launches) < from + 2 && _cuda.LastCudaError == null)
            {
                if (_stop) { why = "stopped by user"; return Outcome.Stopped; }
                if ((Mono.Now - start).TotalSeconds > 8) { why = "GPU stopped responding"; return Outcome.FailRestart; }
                Thread.Sleep(50);
            }
            if (_cuda.LastCudaError != null) { why = "driver/CUDA error: " + _cuda.LastCudaError; return Outcome.FailRestart; }
            if (Interlocked.Read(ref _cuda.Mismatches) > 0) { why = "wrong calculation result"; return Outcome.Fail; }
            while (!_gl.Fallback && _gl.Pictures == pics && !_gl.Closed && !_gl.Crashed && !_stop && (Mono.Now - start).TotalSeconds < 8) Thread.Sleep(20);   // the picture of the last seconds too
            if (_gl.Crashed) { why = Gl.LostText; return Outcome.FailRestart; }
            return BadPicture(ref why) ? Outcome.Fail : Outcome.Pass;
        }

        /// <summary>After a wrong result, back on the stock curve: do the loads still run? False = restart them now.</summary>
        private bool LoadsAlive(int seconds)
        {
            if (LoadsGone()) return _gl != null && _gl.Closed && _gl.ClosedByUser;   // closed by the user: the next step ends the scan, as before
            SetLoad(1.0);
            long launches = Interlocked.Read(ref _cuda.Launches), frames = _gl.Frames;
            DateTime until = Mono.Now.AddSeconds(seconds);
            while (Mono.Now < until && !_stop)
            {
                Thread.Sleep(250);
                if (_gl.Closed && _gl.ClosedByUser) return true;
                if (LoadsGone()) return false;
            }
            return _stop || (Interlocked.Read(ref _cuda.Launches) != launches && _gl.Frames != frames);
        }

        /// <summary>level 0..1 (0 = paused, 0.35 = light); how the two loads share a full load: LoadFill.</summary>
        private void SetLoad(double level)
        {
            if (_cuda != null) { _cuda.Duty = level * _fill.CheckDuty; _cuda.Paused = level <= 0; }
            if (_gl != null) { _gl.Light = _fill.Light; _gl.Extra = _fill.Extra; _gl.Intensity = level * _fill.Draw; }
        }

        /// <summary>Starts CUDA (reference taken now: the curve must be stock) and the 3D window. Null = ok, else why not.</summary>
        private string OpenLoads(bool retry)
        {
            string err = null;
            for (int attempt = 0; attempt < (retry ? 6 : 1) && !_stop; attempt++)
            {
                if (attempt > 0) Thread.Sleep(5000);   // after a driver reset CUDA needs a few seconds to come back
                CloseLoads();
                var c = new CudaLoad();
                if (!c.Open() || !c.Prepare()) { err = "the CUDA load would not start (" + (c.Error ?? c.LastCudaError) + ")."; c.Dispose(); continue; }
                c.Duty = 1.0; _cuda = c; if (!DryRun) c.Guard();
                var g = new GlLoad("Auto-tuner load · closing this window stops the scan", true); _gl = g;   // the heavy load, laptops too
                if (g.Error != null || g.Closed) { err = "the 3D load would not start (" + (g.Error ?? "window closed") + ")."; CloseLoads(); continue; }
                if (!g.OnNvidia)
                {
                    err = "the 3D load is running on \"" + g.Renderer + "\", not the NVIDIA GPU. Desktop: plug the monitor into the NVIDIA card. Laptop: switch to discrete GPU mode, or set this app to the NVIDIA GPU in Windows graphics settings. Then try again.";
                    CloseLoads(); return err;
                }
                if (_failText != null && (Mono.Now - _failAt).TotalSeconds < 90) _failAt = Mono.Now;   // the new window shows the error too
                err = WarmUp();
                if (err != null) CloseLoads(); else StockUnderLoad();
                return err;
            }
            CloseLoads();
            return err ?? "stopped";
        }

        /// <summary>
        /// Runs the loads on the stock curve until the GPU is at its real full-load clock. Measured: for ~20 s after a
        /// load starts the driver can hold it at a low clock at 99% use; a step taken then would look "power-limited".
        /// </summary>
        private string WarmUp()
        {
            _fill.Reset();   // the light load: the warm-up and the stock reading look for the GPU's usual clocks, not a power limit
            _cuda.Start(); SetLoad(1.0);
            // Under full load the GPU sits at its usual voltage: a range above it must not raise the goal to a clock it never
            // runs, one far below it must not lower it to a clock it always runs.
            var reach = _plan.Where(p => TypicalMv <= 0 || p.VoltageMv <= TypicalMv + 5).ToList();
            CurvePoint usual = TypicalMv > 0 ? Smart.Anchor(_stock, TypicalMv + 5) : null;
            int full = usual != null ? usual.BaseMhz : reach.Count > 0 ? reach.Max(p => p.StockMhz) : TypicalMhz;
            int need = (int)(full * 0.85), good = 0, last = 0;
            DateTime start = Mono.Now;
            while (!_stop && (Mono.Now - start).TotalSeconds < WarmUpSeconds)
            {
                Thread.Sleep(1000);
                Sample s = _nvml.Read(); s.VoltageMv = NvCurve.VoltageMv(); Live = s; last = s.CoreMhz;
                if (_cuda.LastCudaError != null) return "the CUDA load stopped (" + _cuda.LastCudaError + ").";
                if (_gl.Error != null || _gl.Closed) return "the 3D load stopped.";
                if (_pictures && _gl.WrongPictures > 0) { _pictures = false; _journal.Write("WARMUP", 0, 0, "the 3D scene does not repeat its picture on the stock curve: that check is off in this scan"); }
                Say(string.Format("Warming up the GPU before the next test: {0} of about {1} MHz…", s.CoreMhz, need));
                good = s.CoreMhz >= need ? good + 1 : 0;
                if (good >= 3) { _journal.Write("WARMUP", 0, last, "took " + (int)(Mono.Now - start).TotalSeconds + " s"); return null; }
            }
            if (_stop) return "stopped";
            if (DryRun) return null;
            return string.Format("under full load the GPU stays at {0} MHz instead of about {1} (silent / battery mode, or another app holding it back?).", last, need);
        }

        /// <summary>Right after the warm-up the stock curve is what the GPU really uses: kept for Apply and the next start, and the
        /// limits of the search ("stock + N") are counted from it.</summary>
        private void StockUnderLoad()
        {
            if (DryRun || _stop) return;
            List<CurvePoint> c = NvCurve.Read();
            if (c == null || c.Count == 0 || c.Any(p => p.OffsetMhz != 0)) return;
            StockRef.Save(c); _stock = c;
            List<CurvePoint> real = Smart.Lift(c, null, TypicalMv, TypicalMhz);
            foreach (ScanPoint sp in _plan)
            {
                CurvePoint p = real.FirstOrDefault(q => q.Slot == sp.Slot);
                if (p != null && Math.Abs(p.BaseMhz - sp.StockMhz) > 2 * Search.FineMhz) sp.StockMhz = p.BaseMhz;
            }
            Changed_();
        }

        private string RestartLoads()
        {
            CloseLoads();
            Thread.Sleep(3000);
            return OpenLoads(true);
        }

        private void CloseLoads()
        {
            if (_cuda != null) { try { _cuda.Dispose(); } catch { } _cuda = null; }
            if (_gl != null) { try { _gl.Close(); } catch { } _gl = null; }
        }
    }
}
