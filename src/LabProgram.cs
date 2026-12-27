using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace GpuLab
{
    internal static class LabProgram
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // the lab's own CUDA helper (HelperLink): before anything else, it touches no settings, files or windows
            if (args.Length >= 2 && args[0] == HelperLink.Arg) return CudaHelper.Run(args[1]);
            if (Array.IndexOf(args, "--writetest") >= 0) return WriteTest();
            if (Array.IndexOf(args, "--picktest") >= 0) return PickTest();
            if (Array.IndexOf(args, "--reapply") >= 0) return Reapply();
            if (Array.IndexOf(args, "--cli") >= 0) return McpCli.Run(args);
            if (Array.IndexOf(args, "--info") >= 0) { try { LabInfo.Save(); return 0; } catch { return 1; } }   // read-only report, no window
            int tx = Array.IndexOf(args, "--taskxml");   // debug: write the startup task's XML to a file, register nothing
            if (tx >= 0 && tx + 1 < args.Length)
            {
                File.WriteAllText(args[tx + 1], StartupTask.BuildXml(StartupTask.TaskExe), Encoding.Unicode);
                return 0;
            }
            if (Array.IndexOf(args, "--shot") < 0) LabPaths.Secure();   // if it can't be: the startup task says so (Install), the lab itself works
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Updater.WaitForOld(args);   // it is closing: not "a lab that is open"
            bool tray = Array.IndexOf(args, TrayTask.Arg) >= 0;
            if (OneLab.Plain(args) && OneLab.Elsewhere(tray, Updater.Current,
                v => MessageBox.Show("GPU Curve Lab " + Updater.Text(v) + " is still open (see the tray). Close it and open " + Updater.Text(Updater.Current) + "?", LabPaths.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes,
                t => MessageBox.Show(t, LabPaths.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information))) return 0;
            if (Array.IndexOf(args, LabBackup.Arg) >= 0) LabBackup.AtStart();
            Updater.AfterUpdate(args);   // started by an update: let the old instance close, delete what it left
            // First start from an early build's folder: bring its data over, and keep "Reapply at startup / wake" on
            // (early builds reapplied from their host app, so no task exists yet and the form would switch it off).
            if (LabPaths.MigrateFromExeFolder() && CurveStore.Load().Auto && StartupTask.InstalledExe() == null)
            {
                string err;
                StartupTask.Install(out err);
            }
            if (Array.IndexOf(args, "--shot") < 0) { StartupTask.Tidy(); if (OneLab.Plain(args)) TrayTask.Refresh(); }   // a preview changes nothing
            Application.Run(new LabForm(tray));
            return 0;
        }

        /// <summary>
        /// Started by the scheduled task (StartupTask, as SYSTEM) at logon and after a wake: puts the saved curve back if the GPU is
        /// on its stock curve. No window. Then stays for the 60 s guard window; see CurveStore. Log: gpu-reapply.log.
        /// </summary>
        private static int Reapply()
        {
            if (LabPaths.Secure() != null) return 6;   // nothing is read or written (no log either) where others could have a hand in it
            Action<string> say = s =>
            {
                try
                {
                    string lp = Path.Combine(LabPaths.Dir, "gpu-reapply.log");
                    List<string> old = File.Exists(lp) ? File.ReadAllLines(lp).ToList() : new List<string>();
                    old.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " " + s);
                    File.WriteAllLines(lp, old.Skip(Math.Max(0, old.Count - 60)).ToArray());
                }
                catch { }
            };
            bool mine;
            using (var one = new Mutex(true, @"Global\GpuCurveLab.Reapply", out mine))
            {
                if (!mine) return 0;   // another reapply is inside its guard window
                try
                {
                    SavedCurve c = CurveStore.Load();
                    int plMw = PowerStore.LoadMw();
                    if (!c.Auto) return 0;
                    // A journal step with no result that no earlier reapply dealt with (see "cut off" below; audit FB-03).
                    string coreOpen = null, memOpen = null; bool coreNew = false, memNew = false;
                    string seenFile = Path.Combine(LabPaths.Dir, "reapply-seen.txt");
                    try
                    {
                        string seen = File.Exists(seenFile) ? File.ReadAllText(seenFile) : "";
                        coreOpen = new Journal(LabPaths.Dir, false).OpenStep(); memOpen = new MemJournal(LabPaths.Dir, false).OpenStep();
                        coreNew = coreOpen != null && !seen.Contains("scan " + coreOpen + "\n");
                        memNew = memOpen != null && !seen.Contains("memory " + memOpen + "\n");
                    }
                    catch { coreNew = memNew = false; }
                    if (!c.HasCore && plMw <= 0 && c.MemMhz == 0 && !coreNew && !memNew) return 0;
                    if (c.Pending && GuardSignal.HeldElsewhere())
                    {
                        // The marker is the open lab window's own: it applied something less than 60 s ago and is alive.
                        // Read as a crash, this switched reapply off after a wake or logon with nothing wrong (audit FB-02).
                        say("the lab window applied a curve or memory clock less than " + CurveStore.GuardSeconds + " s ago (its own guard): skipped");
                        return 0;
                    }
                    if (CurveStore.EndedByShutdown(c))
                    {
                        say("the PC was shut down normally within " + CurveStore.GuardSeconds + " s of the last apply: not a crash");
                        c.Pending = false; CurveStore.Save(c);
                    }
                    if (c.Pending)
                    {
                        c.Auto = false; c.Pending = false;
                        c.Note = string.Format("the PC went down within {0} s of applying {1}{2} ({3:yyyy-MM-dd HH:mm}).", CurveStore.GuardSeconds,
                            LabForm.SettingText(c), "", DateTime.Now);
                        CurveStore.Save(c);
                        // Off means off: the task goes too, or it keeps starting (and exiting) at every logon and wake (audit N-06).
                        // Ticking "Reapply at startup / wake" again installs it again.
                        try { StartupTask.Remove(); } catch { }
                        say("GUARD: " + c.Note + " Reapply switched off, task removed, nothing applied.");
                        return 3;
                    }
                    if (ScanLock.HeldElsewhere()) { say("a scan is running: skipped"); return 0; }
                    // The saved curve was proven on one physical GPU: never write it to another one.
                    using (var nv = new Nvml())
                    {
                        if (!nv.Ok) { say("GPU sensors not readable (GPU off?): skipped"); return 1; }
                        if (nv.Count > 1) { say(nv.Count + " NVIDIA GPUs: not supported, skipped"); return 1; }
                        if (string.IsNullOrEmpty(nv.Identity) || !LabPaths.DataIsFor(nv.Identity)) { say("the saved curve belongs to another GPU: skipped"); return 1; }
                        // The power limit first: it is inside the range the card's maker allows, so it needs no crash guard.
                        if (plMw > 0)
                        {
                            int now, def, min, max; string perr;
                            if (!nv.PowerLimit(out now, out def, out min, out max)) say("power limit: not adjustable on this GPU, skipped");
                            else if (Math.Abs(now - plMw) <= 1000) say("power limit: already " + plMw / 1000 + " W");
                            else if (nv.SetPowerLimit(plMw, out perr)) say("power limit: set to " + plMw / 1000 + " W (was " + now / 1000 + " W)");
                            else say("power limit: NOT set (" + perr + ")");
                        }
                    }
                    // A scan that died with the lab (process ended, logoff) leaves the clock it was testing on the GPU, and
                    // only the lab window put it back: until then every wake found "a curve is already applied" and games
                    // ran an untested clock (audit FB-03). No scan is running (checked above, after the journals were read),
                    // so an open step is a dead one. The journal is not touched: the window still writes the step down as
                    // failed. Once per open step (reapply-seen.txt), or every wake would reset and reapply.
                    // NOT run on hardware yet.
                    // Only a curve that IS the scan's is reset: flat at the step's clock from the step's voltage up (stock
                    // clocks move ~20 MHz with temperature, so within 3 bins). The user's own curve, put back by an earlier
                    // reapply after a reboot, or another tool's, is left alone. The memory offset likewise (below).
                    bool memDead = false; int memDeadMhz = 0;
                    try
                    {
                        List<CurvePoint> left = coreNew || memNew ? StockRef.Read() : null;
                        bool edited = left != null && left.Any(p => p.OffsetMhz != 0);
                        if (coreNew && edited)
                        {
                            string[] f = coreOpen.Split(' '); int omv = 0, omhz = 0;
                            CurvePoint at = f.Length >= 5 && Inv.TryInt(f[3], out omv) && Inv.TryInt(f[4], out omhz) ? Smart.Anchor(left, omv) : null;
                            if (at == null || at.OffsetMhz == 0 || Math.Abs(at.FreqMhz - omhz) > 3 * Search.FineMhz)
                                say("a scan was cut off mid-test (" + coreOpen + "); the curve on the GPU is not that test's, left as it is");
                            else
                                say(NvCurve.ResetToStock() ? "a scan was cut off mid-test (" + coreOpen + "): the curve it left was put back to stock"
                                                           : "a scan was cut off mid-test (" + coreOpen + "), and its curve could NOT be reset: " + NvCurve.LastError);
                        }
                        if (memNew)
                        {
                            string[] f = memOpen.Split(' ');
                            if (f.Length >= 4) Inv.TryInt(f[3], out memDeadMhz);
                            memDead = true;
                            // the memory scan's clock pins; the core one only on a stock curve (a lab curve may need its cap)
                            Nvml.UnlockMemClock(); if (left != null && !edited) Nvml.UnlockClocks();
                            say("a memory scan was cut off mid-test (" + memOpen + ")");
                        }
                        if (coreNew || memNew)
                            File.WriteAllText(seenFile, (coreOpen != null ? "scan " + coreOpen + "\n" : "") + (memOpen != null ? "memory " + memOpen + "\n" : ""));
                    }
                    catch (Exception ex) { say("could not deal with a cut-off scan: " + ex.Message); }
                    bool needCore = false, needMem = false; int memBefore = 0;
                    if (c.HasCore)
                    {
                        List<CurvePoint> cur = NvCurve.Read();
                        if (cur == null || cur.Count == 0) { say("could not read the curve (GPU off?): " + NvCurve.LastError); return 1; }
                        if (cur.Any(p => p.OffsetMhz != 0))
                        {
                            LabMark mark = LabMark.Load(); string ce;
                            if (mark != null && !mark.SameCore(cur.ToDictionary(p => p.Slot, p => p.OffsetMhz))) say("a curve is already applied, but not the one the lab set (another tool?): left as it is");
                            else
                            {
                                say("a curve is already applied: nothing to do");
                                if (mark != null && c.Mv > 0) CurveApply.Cap(cur, c.Mv, c.Mhz, false, out ce);   // the curve can outlive its clock cap
                            }
                        }
                        else needCore = true;
                    }
                    if (c.MemMhz != 0 || memDead)   // after a dead memory scan also when stock is what was saved: its test offset goes
                    {
                        int mo, mmin, mmax, mbase;
                        if (!NvCurve.MemOffset(out mo, out mmin, out mmax, out mbase)) say("memory: not adjustable now (" + NvCurve.LastError + "), skipped");
                        else if (mo == c.MemMhz) say("memory: already " + c.MemMhz.ToString("+0;-0;0") + " MHz");
                        else if (c.MemMhz == 0 && mo != memDeadMhz) say("memory: at " + mo.ToString("+0;-0;0") + " MHz, not the cut-off scan's offset: left as it is");
                        else { needMem = true; memBefore = mo; }
                    }
                    if (!needCore && !needMem) return 0;
                    c.Pending = true;
                    if (!CurveStore.Save(c)) { say("could not write the guard marker: not applied"); return 1; }
                    string problem; bool any = false, memSet = false;
                    // Memory first: its pstates write wipes the core curve's offsets, so on the stock curve it has nothing to
                    // put back, and the curve (with its clock cap) is then written once (audit F-14). NOT run on hardware yet.
                    if (needMem)
                    {
                        if (NvCurve.SetMemOffset(c.MemMhz)) { any = memSet = true; say("memory: set to " + c.MemMhz.ToString("+0;-0;0") + " MHz"); }
                        else
                        {
                            say("memory NOT set: " + NvCurve.LastError);
                            // A failed call can still have changed the memory clock (it took, but the curve could not be put
                            // back): then the crash guard below must stay up like for a success (audit F-03).
                            int mo1, mn1, mx1, mb1;
                            if (NvCurve.MemOffset(out mo1, out mn1, out mx1, out mb1) && mo1 != memBefore) { any = memSet = true; say("memory: it is at " + mo1.ToString("+0;-0") + " MHz now"); }
                        }
                    }
                    if (needCore)
                    {
                        if (CurveApply.Write(c, null, out problem)) { any = true; if (c.Core != 0) say("applied the manual overclock: core " + c.Core.ToString("+0;-0") + " MHz"); else say(string.Format("applied {0} MHz @ {1} mV (margin {2} MHz{3}){4}", c.Mhz, c.Mv, c.Margin, c.Lowered.Count > 0 ? ", " + c.Lowered.Count + " point(s) lowered by hand" : "",
                            CurveApply.LowBy > 0 ? "; the stock curve read " + CurveApply.LowBy + " MHz too low, corrected" : "")); }
                        else say("curve NOT applied: " + problem);
                        int mo2, mn2, mx2, mb2;
                        if (memSet && NvCurve.MemOffset(out mo2, out mn2, out mx2, out mb2) && mo2 != c.MemMhz) say("memory: the curve write changed it to " + mo2.ToString("+0;-0") + " MHz");
                    }
                    if (!any) { CurveStore.ClearPending(); return 4; }
                    LabMark.Note();
                    // Guard window: a clean shutdown / logoff inside it is not a crash.
                    Microsoft.Win32.SystemEvents.SessionEnding += delegate { CurveStore.ClearPending(); };
                    var t = new System.Windows.Forms.Timer { Interval = CurveStore.GuardSeconds * 1000 };
                    t.Tick += delegate { t.Stop(); Application.ExitThread(); };
                    t.Start();
                    Application.Run();
                    CurveStore.ClearPending();
                    return 0;
                }
                catch (Exception ex) { say("EXCEPTION " + ex.Message); return 5; }
                finally { try { one.ReleaseMutex(); } catch { } }
            }
        }

        /// <summary>
        /// Debug: for each of the three recommendations, builds the exact curve Apply would write (Flatten), checks that
        /// the Apply dialog would call it TESTED, writes it, reads it back, resets. At idle, no load: the GPU never runs
        /// the clocks. The curve is always left stock (checked). Result in lab-picktest.txt.
        /// </summary>
        private static int PickTest()
        {
            var log = new StringBuilder(); int rc = 1; int Margin = LabSettings.LoadMarginMhz();
            Action<string> say = s => log.AppendLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s);
            try
            {
                if (ScanLock.HeldElsewhere()) { say("a scan is running: skipped"); return rc = 2; }
                string pf = Path.Combine(LabPaths.Dir, "profile.txt");
                UsualLoad usual = UsualLoad.Parse(File.Exists(pf) ? File.ReadAllLines(pf) : null);
                int typMv = usual.Mv, typMhz = usual.Mhz;
                List<CurvePoint> stock = NvCurve.Read();
                if (stock == null || stock.Count == 0) { say("read failed: " + NvCurve.LastError); return rc = 1; }
                if (stock.Any(p => p.OffsetMhz != 0)) { say("curve is not stock (" + stock.Count(p => p.OffsetMhz != 0) + " edited points): test skipped"); return rc = 2; }
                say("curve is stock, usual load " + typMhz + " MHz @ " + typMv + " mV");
                List<ScanPoint> plan = Smart.PlanScan(stock, typMv, LabSettings.LoadRange());
                new Journal(LabPaths.Dir, false).Replay(plan, false);
                plan = Smart.Visible(plan);
                usual.FullProven = Smart.SameSpeed(plan, typMhz, Margin) != null;
                say("results compared with " + usual.RefMhz + " MHz @ " + usual.RefMv + " mV");
                foreach (ScanPoint sp in plan) say(string.Format("  {0} mV: proven {1} MHz (row's own search result {2}, ran at {3} mV)", sp.VoltageMv, Smart.ProvenAt(plan, sp.VoltageMv), sp.StableMhz, sp.LiveMv));
                int rmin, rmax; NvCurve.CoreRange(out rmin, out rmax);
                var picks = new[] { new KeyValuePair<string, Smart.Pick>("same speed", Smart.SameSpeed(plan, usual.RefMhz, Margin)),
                                    new KeyValuePair<string, Smart.Pick>("best efficiency", Smart.BestEfficiency(plan, Margin)),
                                    new KeyValuePair<string, Smart.Pick>("max OC", Smart.MaxOc(plan, Margin)) };
                int bad = 0;
                foreach (var kv in picks)
                {
                    Smart.Pick k = kv.Value;
                    if (k == null) { say(kv.Key + ": NO PICK"); bad++; continue; }
                    CurvePoint at = Smart.Anchor(stock, k.Mv);
                    bool tested = at != null && Smart.IsTested(plan, at.VoltageMv, k.Mhz);
                    Dictionary<int, int> want = Smart.Flatten(stock, k.Mv, k.Mhz, plan, Margin);
                    bool inRange = want.Count > 0 && want.Values.Min() >= rmin && want.Values.Max() <= rmax;
                    // every clock the curve allows at a voltage must be proven there (or be stock / below stock)
                    int unproven = 0;
                    foreach (CurvePoint p in stock)
                    {
                        int t = p.BaseMhz + want[p.Slot];
                        if (t > p.BaseMhz + 1 && t > Smart.ProvenAt(plan, p.VoltageMv)) unproven++;
                    }
                    say(string.Format("{0}: {1} MHz @ {2} mV | Apply dialog says {3} | offsets {4:+0;-0;0} .. {5:+0;-0;0} ({6}) | points above stock without proof: {7}",
                        kv.Key, k.Mhz, k.Mv, tested ? "TESTED" : "NOT TESTED", want.Values.Min(), want.Values.Max(), inRange ? "in range" : "OUT OF RANGE", unproven));
                    if (!tested || !inRange || unproven > 0) { bad++; continue; }
                    bool w = NvCurve.WriteOffsets(want, true);
                    Thread.Sleep(300);
                    List<CurvePoint> back = NvCurve.Read();
                    int wrong = back == null ? -1 : stock.Count(s0 => { CurvePoint b = back.FirstOrDefault(p => p.Slot == s0.Slot); return b == null || b.OffsetMhz != want[s0.Slot]; });
                    bool r = NvCurve.ResetToStock();
                    Thread.Sleep(300);
                    List<CurvePoint> after = NvCurve.Read();
                    int left = after == null ? -1 : after.Count(p => p.OffsetMhz != 0);
                    say(string.Format("   write {0}, read-back wrong offsets {1}, reset {2}, edited points after reset {3}", w ? "ok" : "FAILED " + NvCurve.LastError, wrong, r ? "ok" : "FAILED", left));
                    if (!w || wrong != 0 || !r || left != 0) bad++;
                }
                rc = bad == 0 ? 0 : 4;
                say(rc == 0 ? "RESULT: PASS" : "RESULT: FAIL (" + bad + ")");
                return rc;
            }
            catch (Exception ex) { say("EXCEPTION " + ex); return rc = 5; }
            finally
            {
                try { NvCurve.ResetToStock(); Thread.Sleep(200); List<CurvePoint> end = NvCurve.Read(); say("final: edited points " + (end == null ? -1 : end.Count(p => p.OffsetMhz != 0))); } catch { }
                try { File.WriteAllText(Path.Combine(LabPaths.Dir, "lab-picktest.txt"), log.ToString()); } catch { }
            }
        }

        /// <summary>
        /// Debug: proves the curve write path on this driver without any risk to stability. Caps the curve 15 MHz under
        /// its top clock (the exact Flatten + WriteOffsets path Apply uses; it only LOWERS clocks, at voltages the GPU
        /// never reaches), reads it back, resets, reads back. Result in lab-writetest.txt. Skipped if the curve is not stock.
        /// </summary>
        private static int WriteTest()
        {
            var log = new StringBuilder(); int rc = 1;
            Action<string> say = s => log.AppendLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s);
            try
            {
                List<CurvePoint> stock = NvCurve.Read();
                if (stock == null || stock.Count == 0) { say("read failed: " + NvCurve.LastError); return rc = 1; }
                CurvePoint top = stock.Last();
                say(string.Format("stock: {0} points, top {1} MHz @ {2} mV, edited {3}", stock.Count, top.FreqMhz, top.VoltageMv, stock.Count(p => p.OffsetMhz != 0)));
                if (stock.Any(p => p.OffsetMhz != 0)) { say("curve is not stock: test skipped"); return rc = 2; }
                int rmin, rmax; NvCurve.CoreRange(out rmin, out rmax); say("offset range " + rmin + " .. " + rmax);

                int cap = top.BaseMhz - 15;
                Dictionary<int, int> want = Smart.Flatten(stock, top.VoltageMv, cap, null, 0);
                say(string.Format("cap at {0} MHz: {1} slots change, offsets {2} .. {3}", cap, want.Count(kv => kv.Value != 0), want.Values.Min(), want.Values.Max()));
                if (want.Values.Max() > 0) { say("ABORT: the test curve would raise a clock"); return rc = 3; }

                bool w = NvCurve.WriteOffsets(want, true);
                say("write: " + (w ? "ok" : "FAILED " + NvCurve.LastError));
                Thread.Sleep(300);
                List<CurvePoint> back = NvCurve.Read();
                int badOff = 0, badFreq = 0, badBase = 0, maxBaseDrift = 0;
                if (back == null) say("read-back failed: " + NvCurve.LastError);
                else
                    foreach (CurvePoint s in stock)
                    {
                        CurvePoint b = back.FirstOrDefault(p => p.Slot == s.Slot);
                        if (b == null) { badOff++; continue; }
                        if (b.OffsetMhz != want[s.Slot]) badOff++;
                        if (Math.Abs(b.FreqMhz - (s.BaseMhz + want[s.Slot])) > 25) badFreq++;
                        int drift = Math.Abs(b.BaseMhz - s.BaseMhz); maxBaseDrift = Math.Max(maxBaseDrift, drift);
                        if (drift > 25) badBase++;
                        if (want[s.Slot] != 0) say(string.Format("  slot {0} {1} mV: stock {2}, asked {3:+0;-0;0}, now {4} MHz (offset {5:+0;-0;0})", s.Slot, s.VoltageMv, s.BaseMhz, want[s.Slot], b.FreqMhz, b.OffsetMhz));
                    }
                say(string.Format("read-back: wrong offsets {0}, wrong clocks {1}, base (clock - offset) off by more than 25 MHz on {2} points, largest base drift {3} MHz", badOff, badFreq, badBase, maxBaseDrift));

                bool r = NvCurve.ResetToStock();
                Thread.Sleep(300);
                List<CurvePoint> after = NvCurve.Read();
                int left = after == null ? -1 : after.Count(p => p.OffsetMhz != 0);
                say("reset: " + (r ? "ok" : "FAILED " + NvCurve.LastError) + ", edited points after reset: " + left + (after != null ? ", top " + after.Last().FreqMhz + " MHz" : ""));
                rc = w && r && back != null && badOff == 0 && badFreq == 0 && badBase == 0 && left == 0 ? 0 : 4;
                say(rc == 0 ? "RESULT: PASS" : "RESULT: FAIL");
                return rc;
            }
            catch (Exception ex)
            {
                say("EXCEPTION " + ex);
                try { NvCurve.ResetToStock(); say("reset after exception: done"); } catch { }
                return rc = 5;
            }
            finally { try { File.WriteAllText(Path.Combine(LabPaths.Dir, "lab-writetest.txt"), log.ToString()); } catch { } }
        }
    }
}
