using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace GpuLab
{
    /// <summary>
    /// Headless JSON CLI for automation and the GpuCurveLab MCP server.
    /// Usage: GpuCurveLab.exe --cli &lt;command&gt; [--out &lt;json-file&gt;] [options...]
    /// Because the exe is built as /target:winexe, --out is the reliable way to capture structured JSON output.
    /// </summary>
    internal static class McpCli
    {
        private const string StopEventName = @"Global\GpuCurveLab.Stop";
        private const int ManualCoreMhz = 500;
        private const int ManualMemMinMhz = -1000;
        private const int ManualMemMaxMhz = 3000;

        public static int Run(string[] args)
        {
            string outPath = ArgVal(args, "--out");
            int idx = Array.IndexOf(args, "--cli");
            string cmd = (idx >= 0 && idx + 1 < args.Length) ? args[idx + 1].ToLowerInvariant() : "";
            var res = new Dictionary<string, object>();
            int rc = 0;

            try
            {
                if (cmd != "help" && cmd != "live" && cmd != "curve-read" && cmd != "info"
                    && cmd != "stop-scan" && cmd != "check-updates" && cmd != "pawnio-status" && cmd != "guard-wait")
                {
                    LabPaths.Secure();
                }

                switch (cmd)
                {
                    case "help":
                    case "":
                        res["ok"] = true;
                        res["commands"] = new[] {
                            "live", "curve-read", "info", "apply-curve", "apply-manual",
                            "apply-memory", "reset-stock", "power-limit", "reapply-task",
                            "tray-task", "export", "import", "reset-journal", "profile",
                            "scan", "mem-scan", "stop-scan", "load-test", "check-updates",
                            "pawnio-status", "pawnio-install", "guard-wait"
                        };
                        break;
                    case "guard-wait":
                        return CmdGuardWait();
                    case "live":
                        rc = CmdLive(res);
                        break;
                    case "curve-read":
                        rc = CmdCurveRead(res);
                        break;
                    case "info":
                        rc = CmdInfo(res);
                        break;
                    case "apply-curve":
                        rc = CmdApplyCurve(args, res);
                        break;
                    case "apply-manual":
                        rc = CmdApplyManual(args, res);
                        break;
                    case "apply-memory":
                        rc = CmdApplyMemory(args, res);
                        break;
                    case "reset-stock":
                        rc = CmdResetStock(args, res);
                        break;
                    case "power-limit":
                        rc = CmdPowerLimit(args, res);
                        break;
                    case "reapply-task":
                        rc = CmdReapplyTask(args, res);
                        break;
                    case "tray-task":
                        rc = CmdTrayTask(args, res);
                        break;
                    case "export":
                        rc = CmdExport(args, res);
                        break;
                    case "import":
                        rc = CmdImport(args, res);
                        break;
                    case "reset-journal":
                        rc = CmdResetJournal(args, res);
                        break;
                    case "profile":
                        rc = CmdProfile(args, res);
                        break;
                    case "scan":
                        rc = CmdScan(args, res);
                        break;
                    case "mem-scan":
                        rc = CmdMemScan(args, res);
                        break;
                    case "stop-scan":
                        rc = CmdStopScan(res);
                        break;
                    case "load-test":
                        rc = CmdLoadTest(args, res);
                        break;
                    case "check-updates":
                        rc = CmdCheckUpdates(res);
                        break;
                    case "pawnio-status":
                        rc = CmdPawnIoStatus(res);
                        break;
                    case "pawnio-install":
                        rc = CmdPawnIoInstall(res);
                        break;
                    default:
                        res["ok"] = false;
                        res["error"] = "Unknown --cli command: " + cmd;
                        rc = 2;
                        break;
                }
            }
            catch (Exception ex)
            {
                res["ok"] = false;
                res["error"] = ex.Message;
                res["exception"] = ex.GetType().Name;
                rc = 1;
            }

            if (!res.ContainsKey("command")) res["command"] = cmd;
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            string json = js.Serialize(res);
            try
            {
                if (!string.IsNullOrEmpty(outPath))
                {
                    File.WriteAllText(outPath, json, new UTF8Encoding(false));
                }
                else
                {
                    Console.WriteLine(json);
                }
            }
            catch { }
            return rc;
        }

        private static string ArgVal(string[] args, string flag)
        {
            int i = Array.IndexOf(args, flag);
            if (i >= 0 && i + 1 < args.Length) return args[i + 1];
            return null;
        }

        private static bool HasFlag(string[] args, string flag)
        {
            return Array.IndexOf(args, flag) >= 0;
        }

        private static bool TryArgInt(string[] args, string flag, out int val)
        {
            val = 0;
            string s = ArgVal(args, flag);
            return s != null && Inv.TryInt(s, out val);
        }

        private static bool IsOnBattery()
        {
            return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
        }

        /// <summary>
        /// Runs the 60 s crash-guard window in a detached process so short-lived CLI calls keep GuardSignal held
        /// while gpu-curve.txt has Pending=true (prevents a wake reapply from falsely treating an apply as a crash).
        /// </summary>
        private static int CmdGuardWait()
        {
            GuardSignal.Hold();
            SessionEndingEventHandler onEnd = delegate { CurveStore.ClearPending(); };
            try
            {
                SystemEvents.SessionEnding += onEnd;
                using (var t = new System.Windows.Forms.Timer { Interval = CurveStore.GuardSeconds * 1000 })
                {
                    t.Tick += delegate { t.Stop(); Application.ExitThread(); };
                    t.Start();
                    Application.Run();
                }
                return 0;
            }
            finally
            {
                try { SystemEvents.SessionEnding -= onEnd; } catch { }
                CurveStore.ClearPending();
                GuardSignal.Release();
            }
        }

        /// <summary>
        /// Hands the active GuardSignal off to a detached `--cli guard-wait` process with no gap where
        /// Pending=true without a held signal. Falls back to waiting inline if the child fails to start.
        /// Caller must hold GuardSignal before calling and call GuardSignal.Release() after this returns.
        /// </summary>
        private static void StartDetachedGuard()
        {
            bool handedOff = false;
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                var psi = new ProcessStartInfo(exe, "--cli guard-wait")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process child = Process.Start(psi);
                if (child != null)
                {
                    DateTime waitUntil = DateTime.UtcNow.AddMilliseconds(2000);
                    while (DateTime.UtcNow < waitUntil)
                    {
                        if (GuardSignal.HeldElsewhere()) { handedOff = true; break; }
                        if (child.HasExited) break;
                        Thread.Sleep(50);
                    }
                    child.Dispose();
                }
            }
            catch
            {
                handedOff = false;
            }

            if (!handedOff)
            {
                // Safe fallback: hold GuardSignal and keep Pending=true inline for the guard window.
                SessionEndingEventHandler onEnd = delegate { CurveStore.ClearPending(); };
                try
                {
                    SystemEvents.SessionEnding += onEnd;
                    using (var t = new System.Windows.Forms.Timer { Interval = CurveStore.GuardSeconds * 1000 })
                    {
                        t.Tick += delegate { t.Stop(); Application.ExitThread(); };
                        t.Start();
                        Application.Run();
                    }
                }
                finally
                {
                    try { SystemEvents.SessionEnding -= onEnd; } catch { }
                    CurveStore.ClearPending();
                }
            }
        }

        private static int CmdLive(Dictionary<string, object> res)
        {
            using (var nv = new Nvml())
            {
                if (!nv.Ok) { res["ok"] = false; res["error"] = "NVML not available"; return 1; }
                Sample s = nv.Read();
                s.VoltageMv = NvCurve.VoltageMv();
                int memC = NvCurve.MemoryTempC();
                int pn, pd, pmin, pmax;
                bool pset = nv.PowerLimit(out pn, out pd, out pmin, out pmax);
                nv.PowerLimitRaw(out pn, out pd, out pmin, out pmax);
                int mo, mmin, mmax, mbase;
                bool mok = NvCurve.MemOffset(out mo, out mmin, out mmax, out mbase);
                List<CurvePoint> cur = NvCurve.Read();
                LabMark mark = LabMark.Load();
                LabMark live = LabMark.Live();
                string diff = (mark != null && live != null) ? mark.Differs(live) : null;

                res["ok"] = true;
                res["gpu_name"] = nv.Name;
                res["gpu_count"] = nv.Count;
                res["core_mhz"] = s.CoreMhz;
                res["voltage_mv"] = s.VoltageMv;
                res["temp_c"] = s.TempC;
                res["mem_temp_c"] = memC;
                res["power_w"] = Math.Round(s.PowerW, 1);
                res["power_limit_w"] = Math.Round(s.PowerLimitW, 1);
                res["load_pct"] = s.LoadPct;
                res["mem_mhz"] = s.MemMhz;
                res["pstate"] = s.PState;
                res["throttle_reasons"] = Nvml.ReasonText(s.Reasons & ~0x400UL);
                res["pause_at_c"] = nv.PauseAtC();
                res["max_core_mhz"] = nv.MaxCoreMhz();
                res["curve_edited_points"] = cur == null ? -1 : cur.Count(p => p.OffsetMhz != 0);
                res["mem_offset_readable"] = mok;
                res["mem_offset_mhz"] = mok ? mo : 0;
                res["mem_offset_min_mhz"] = mok ? mmin : 0;
                res["mem_offset_max_mhz"] = mok ? mmax : 0;
                res["power_limit_adjustable"] = pset;
                res["power_limit_now_w"] = pn > 0 ? Math.Round(pn / 1000.0, 1) : 0;
                res["power_limit_default_w"] = pd > 0 ? Math.Round(pd / 1000.0, 1) : 0;
                res["power_limit_min_w"] = pmin > 0 ? Math.Round(pmin / 1000.0, 1) : 0;
                res["power_limit_max_w"] = pmax > 0 ? Math.Round(pmax / 1000.0, 1) : 0;
                res["outside_diff"] = diff ?? "";
                res["other_tuners"] = OtherTuners.Running();
                res["reapply_task"] = StartupTask.Describe();
                res["tray_task"] = TrayTask.On;
                res["scan_running"] = ScanLock.HeldElsewhere();
                return 0;
            }
        }

        private static int CmdCurveRead(Dictionary<string, object> res)
        {
            List<CurvePoint> c = NvCurve.Read();
            if (c == null || c.Count == 0)
            {
                res["ok"] = false;
                res["error"] = "Could not read curve: " + NvCurve.LastError;
                return 1;
            }
            int rmin, rmax;
            NvCurve.CoreRange(out rmin, out rmax);
            var pts = new List<Dictionary<string, int>>();
            foreach (CurvePoint p in c)
            {
                var d = new Dictionary<string, int>();
                d["slot"] = p.Slot;
                d["mv"] = p.VoltageMv;
                d["stock_mhz"] = p.BaseMhz;
                d["freq_mhz"] = p.FreqMhz;
                d["offset_mhz"] = p.OffsetMhz;
                pts.Add(d);
            }
            res["ok"] = true;
            res["point_count"] = c.Count;
            res["offset_min_mhz"] = rmin;
            res["offset_max_mhz"] = rmax;
            res["edited_count"] = c.Count(p => p.OffsetMhz != 0);
            res["points"] = pts;
            return 0;
        }

        private static int CmdInfo(Dictionary<string, object> res)
        {
            string p = LabInfo.Save();
            res["ok"] = true;
            res["path"] = p;
            res["text"] = File.ReadAllText(p, Encoding.UTF8);
            return 0;
        }

        private static int CmdApplyCurve(string[] args, Dictionary<string, object> res)
        {
            int mv, mhz;
            if (!TryArgInt(args, "--mv", out mv) || !TryArgInt(args, "--mhz", out mhz) || mv <= 0 || mhz <= 0)
            {
                res["ok"] = false;
                res["error"] = "Required: --mv <mV> --mhz <MHz>";
                return 2;
            }
            int margin;
            if (!TryArgInt(args, "--margin", out margin)) margin = LabSettings.LoadMarginMhz();
            margin = Search.ClampMargin(margin);
            bool force = HasFlag(args, "--force");

            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }

            var lowered = new SortedDictionary<int, int>();
            string rawLowered = ArgVal(args, "--lowered");
            if (!string.IsNullOrEmpty(rawLowered))
            {
                foreach (string entry in rawLowered.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] f = entry.Split(':');
                    int pmv, pmhz;
                    if (f.Length == 2 && Inv.TryInt(f[0], out pmv) && Inv.TryInt(f[1], out pmhz) && pmv > 0 && pmhz > 0)
                    {
                        lowered[pmv] = pmhz;
                    }
                }
            }

            using (var nv = new Nvml())
            {
                if (!nv.Ok || nv.Count > 1) { res["ok"] = false; res["error"] = "Single NVIDIA GPU required."; return 1; }
                LabPaths.BindGpu(nv.Identity);
            }

            List<CurvePoint> stock = StockRef.Read();
            if (stock == null || stock.Count == 0) { res["ok"] = false; res["error"] = "Could not read curve: " + NvCurve.LastError; return 1; }
            List<ScanPoint> plan = CurveApply.LoadPlan(stock);
            CurvePoint anchor = Smart.Anchor(stock, mv);
            if (anchor == null) { res["ok"] = false; res["error"] = "No curve point at or below " + mv + " mV"; return 1; }
            bool tested = Smart.IsTested(plan, anchor.VoltageMv, mhz);
            if (!tested && (!force || !HasFlag(args, "--confirm")))
            {
                res["ok"] = false;
                res["tested"] = false;
                res["error"] = string.Format(
                    "{0} MHz @ {1} mV is NOT proven by the scan. An untested clock can crash the GPU or freeze the PC. Pass both --force and --confirm to override.",
                    mhz, mv);
                return 4;
            }

            SavedCurve prev = CurveStore.Load();
            SavedCurve want = prev.Copy();
            want.Manual = false;
            want.Core = 0;
            want.Mv = mv;
            want.Mhz = mhz;
            want.Margin = margin;
            want.Lowered = lowered;
            want.Note = "";
            // Mirror LabForm.Points.cs: a manual overclock's memory offset goes with it; memory window's offset stays.
            bool dropMem = prev.Manual && want.MemMhz != 0;
            if (dropMem) want.MemMhz = 0;

            bool holding = false;
            try
            {
                GuardSignal.Hold();
                holding = true;
                want.Pending = true;
                if (!CurveStore.Save(want))
                {
                    res["ok"] = false;
                    res["error"] = "Could not write gpu-curve.txt (the crash guard needs it). Nothing was applied.";
                    return 1;
                }

                string problem = null;
                bool ok = !dropMem || NvCurve.SetMemOffset(0);
                if (ok) ok = CurveApply.Write(want, plan, out problem);
                else { problem = "the memory clock could not be set to stock: " + NvCurve.LastError; NvCurve.ResetToStock(); }

                if (!ok)
                {
                    prev.Pending = false;
                    CurveStore.Save(prev);
                    LabMark.Note();
                    res["ok"] = false;
                    res["error"] = problem;
                    return 1;
                }

                if (HasFlag(args, "--auto"))
                {
                    string terr;
                    bool tok = StartupTask.Install(out terr);
                    want.Auto = tok;
                    res["reapply_task_ok"] = tok;
                    if (!tok) res["reapply_task_error"] = terr;
                }
                else if (HasFlag(args, "--no-auto"))
                {
                    StartupTask.Remove();
                    want.Auto = false;
                    res["reapply_task_ok"] = true;
                }

                want.Pending = true;
                want.Note = "";
                CurveStore.Save(want);
                StartDetachedGuard();

                res["ok"] = true;
                res["mv"] = mv;
                res["mhz"] = mhz;
                res["margin_mhz"] = margin;
                res["tested"] = tested;
                res["low_by_corrected_mhz"] = CurveApply.LowBy;
                res["auto_reapply"] = want.Auto;
                res["guard_seconds"] = CurveStore.GuardSeconds;
                return 0;
            }
            finally
            {
                if (holding) GuardSignal.Release();
            }
        }

        private static int CmdApplyManual(string[] args, Dictionary<string, object> res)
        {
            int coreMhz;
            if (!TryArgInt(args, "--core-mhz", out coreMhz))
            {
                res["ok"] = false;
                res["error"] = "Required: --core-mhz <offset>";
                return 2;
            }
            int memMhz = 0;
            bool hasMem = TryArgInt(args, "--mem-mhz", out memMhz);
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }

            if (coreMhz == 0 && (!hasMem || memMhz == 0))
            {
                return CmdResetStock(args, res);
            }

            if (!HasFlag(args, "--confirm"))
            {
                res["ok"] = false;
                res["error"] = "Manual overclocks are untested by the scan and can crash the GPU or freeze the PC. Pass --confirm to proceed.";
                return 4;
            }

            if (coreMhz > Search.DefaultMaxAboveStockMhz && !HasFlag(args, "--confirm-high-oc"))
            {
                res["ok"] = false;
                res["error"] = string.Format(
                    "Set the core to +{0} MHz? Most GPUs crash far below +{1} MHz: the screen goes black or the PC freezes. Save your work first and pass --confirm-high-oc to proceed.",
                    coreMhz, Search.DefaultMaxAboveStockMhz);
                return 4;
            }

            int rmin = 0, rmax = 0;
            NvCurve.CoreRange(out rmin, out rmax);
            int cMin = Math.Max(-ManualCoreMhz, rmin < 0 ? rmin : -ManualCoreMhz);
            int cMax = Math.Min(ManualCoreMhz, rmax > 0 ? rmax : ManualCoreMhz);
            if (coreMhz < cMin || coreMhz > cMax)
            {
                res["ok"] = false;
                res["error"] = string.Format("Core offset {0} MHz is outside allowed range ({1} .. +{2} MHz).", coreMhz, cMin, cMax);
                return 2;
            }

            int prevMem = 0, mmin = 0, mmax = 0, mbase = 0;
            bool memOk = NvCurve.MemOffset(out prevMem, out mmin, out mmax, out mbase);
            if (hasMem)
            {
                if (!memOk)
                {
                    res["ok"] = false;
                    res["error"] = "Memory offset is not adjustable on this GPU.";
                    return 1;
                }
                int allowedMemMin = Math.Max(ManualMemMinMhz, mmin);
                int allowedMemMax = Math.Min(ManualMemMaxMhz, mmax);
                if (memMhz < allowedMemMin || memMhz > allowedMemMax)
                {
                    res["ok"] = false;
                    res["error"] = string.Format("Memory offset {0} MHz is outside allowed range ({1} .. +{2} MHz).", memMhz, allowedMemMin, allowedMemMax);
                    return 2;
                }
            }

            List<CurvePoint> cur = NvCurve.Read();
            if (cur == null || cur.Count == 0)
            {
                res["ok"] = false;
                res["error"] = "Could not read curve: " + NvCurve.LastError;
                return 1;
            }
            CurvePoint top = cur.Last();

            SavedCurve prev = CurveStore.Load();
            int targetMem = hasMem ? memMhz : prev.MemMhz;
            var want = new SavedCurve
            {
                Manual = true,
                Core = coreMhz,
                MemMhz = targetMem,
                StandMv = coreMhz != 0 ? top.VoltageMv : 0,
                StandMhz = coreMhz != 0 ? top.BaseMhz + coreMhz : 0,
                Auto = prev.Auto,
                Pending = true,
                Note = ""
            };

            bool holding = false;
            try
            {
                GuardSignal.Hold();
                holding = true;
                if (!CurveStore.Save(want))
                {
                    res["ok"] = false;
                    res["error"] = "Could not write gpu-curve.txt (the crash guard needs it). Nothing was changed.";
                    return 1;
                }

                // Mirror LabForm.Manual.cs: marker first, then stock, memory, core (memory write wipes core offsets).
                string problem = NvCurve.ResetToStock() ? null : NvCurve.LastError;
                if (problem == null && memOk && !NvCurve.SetMemOffset(targetMem)) problem = "memory clock: " + NvCurve.LastError;
                if (problem == null && coreMhz != 0) CurveApply.Write(want, null, out problem);

                if (problem != null)
                {
                    bool stock = NvCurve.ResetToStock() & (!memOk || NvCurve.SetMemOffset(0));
                    prev.Pending = false;
                    CurveStore.Save(prev);
                    LabMark.Note();
                    res["ok"] = false;
                    res["error"] = problem + (stock ? " (GPU reset to stock)" : " (GPU could not be reset to stock: restart the PC)");
                    return 1;
                }

                if (HasFlag(args, "--auto"))
                {
                    string terr;
                    bool tok = StartupTask.Install(out terr);
                    want.Auto = tok;
                    res["reapply_task_ok"] = tok;
                    if (!tok) res["reapply_task_error"] = terr;
                }
                else if (HasFlag(args, "--no-auto"))
                {
                    StartupTask.Remove();
                    want.Auto = false;
                    res["reapply_task_ok"] = true;
                }

                want.Pending = true;
                want.Note = "";
                CurveStore.Save(want);
                LabMark.Note();
                StartDetachedGuard();

                res["ok"] = true;
                res["core_offset_mhz"] = coreMhz;
                res["mem_offset_mhz"] = targetMem;
                res["auto_reapply"] = want.Auto;
                res["guard_seconds"] = CurveStore.GuardSeconds;
                return 0;
            }
            finally
            {
                if (holding) GuardSignal.Release();
            }
        }

        private static int CmdApplyMemory(string[] args, Dictionary<string, object> res)
        {
            int memMhz;
            if (!TryArgInt(args, "--mem-mhz", out memMhz))
            {
                res["ok"] = false;
                res["error"] = "Required: --mem-mhz <offset>";
                return 2;
            }
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }

            int before = 0, mmin = 0, mmax = 0, mbase = 0;
            if (!NvCurve.MemOffset(out before, out mmin, out mmax, out mbase))
            {
                res["ok"] = false;
                res["error"] = "Memory offset is not adjustable on this GPU.";
                return 1;
            }
            int allowedMemMin = Math.Max(ManualMemMinMhz, mmin);
            int allowedMemMax = Math.Min(ManualMemMaxMhz, mmax);
            if (memMhz < allowedMemMin || memMhz > allowedMemMax)
            {
                res["ok"] = false;
                res["error"] = string.Format("Memory offset {0} MHz is outside allowed range ({1} .. +{2} MHz).", memMhz, allowedMemMin, allowedMemMax);
                return 2;
            }

            SavedCurve c = CurveStore.Load();
            int prevMem = c.MemMhz;
            bool prevManual = c.Manual;

            bool holding = false;
            try
            {
                GuardSignal.Hold();
                holding = true;
                c.MemMhz = memMhz;
                if (c.Core == 0) c.Manual = false;
                c.Pending = true;
                if (!CurveStore.Save(c))
                {
                    res["ok"] = false;
                    res["error"] = "Could not write gpu-curve.txt (the crash guard needs it). Nothing was changed.";
                    return 1;
                }

                if (!NvCurve.SetMemOffset(memMhz))
                {
                    string err = NvCurve.LastError;
                    int now = 0, mn = 0, mx = 0, bs = 0;
                    bool read = NvCurve.MemOffset(out now, out mn, out mx, out bs);
                    bool same = read && now == before;
                    if (read && !same)
                    {
                        // Mirror LabForm.Memory.cs: failed call still changed hardware clock -> keep guard up!
                        if (now != memMhz) { c.MemMhz = prevMem; c.Manual = prevManual; }
                        CurveStore.Save(c);
                        LabMark.Note();
                        StartDetachedGuard();
                        res["ok"] = false;
                        res["error"] = string.Format("The memory clock changed to {0:+0;-0;0} MHz, but the driver reported: {1}", now, err);
                        return 1;
                    }
                    c.MemMhz = prevMem;
                    c.Manual = prevManual;
                    c.Pending = false;
                    CurveStore.Save(c);
                    LabMark.Note();
                    res["ok"] = false;
                    res["error"] = "Memory offset failed: " + err;
                    return 1;
                }

                bool coreOk = true;
                if (c.HasCore)
                {
                    string problem;
                    coreOk = CurveApply.Write(c, null, out problem);
                    res["core_reapply_ok"] = coreOk;
                    if (!coreOk) res["core_reapply_error"] = problem;
                }
                LabMark.Note();
                StartDetachedGuard();

                res["ok"] = coreOk;
                res["mem_offset_mhz"] = memMhz;
                res["guard_seconds"] = CurveStore.GuardSeconds;
                return coreOk ? 0 : 1;
            }
            finally
            {
                if (holding) GuardSignal.Release();
            }
        }

        private static int CmdResetStock(string[] args, Dictionary<string, object> res)
        {
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }
            bool keepPower = HasFlag(args, "--keep-power");
            bool coreOk = NvCurve.ResetToStock();
            Nvml.UnlockClocks();
            Nvml.UnlockMemClock();
            bool memOk = true;
            int mo, mmin, mmax, mbase;
            if (NvCurve.MemOffset(out mo, out mmin, out mmax, out mbase) && mo != 0)
            {
                memOk = NvCurve.SetMemOffset(0);
            }
            SavedCurve c = CurveStore.Load();
            c.Mv = 0; c.Mhz = 0; c.Core = 0; c.Manual = false; c.MemMhz = 0; c.Pending = false; c.Note = "";
            c.Lowered.Clear();
            CurveStore.Save(c);

            if (!keepPower)
            {
                using (var nv = new Nvml())
                {
                    int pn, pd, pmin, pmax; string perr;
                    if (nv.Ok && nv.PowerLimit(out pn, out pd, out pmin, out pmax) && pd > 0)
                    {
                        nv.SetPowerLimit(pd, out perr);
                    }
                }
                PowerStore.SaveMw(0);
            }
            LabMark.Note();

            res["ok"] = coreOk && memOk;
            res["core_reset"] = coreOk;
            res["mem_reset"] = memOk;
            res["power_kept"] = keepPower;
            if (!coreOk) res["error"] = NvCurve.LastError;
            return (coreOk && memOk) ? 0 : 1;
        }

        private static int CmdPowerLimit(string[] args, Dictionary<string, object> res)
        {
            using (var nv = new Nvml())
            {
                if (!nv.Ok) { res["ok"] = false; res["error"] = "NVML not available"; return 1; }
                int pn, pd, pmin, pmax;
                bool adjustable = nv.PowerLimit(out pn, out pd, out pmin, out pmax);
                nv.PowerLimitRaw(out pn, out pd, out pmin, out pmax);

                if (HasFlag(args, "--default"))
                {
                    if (!adjustable || pd <= 0) { res["ok"] = false; res["error"] = "Power limit is not adjustable on this GPU."; return 1; }
                    string err;
                    if (!nv.SetPowerLimit(pd, out err)) { res["ok"] = false; res["error"] = err; return 1; }
                    PowerStore.SaveMw(0);
                    res["ok"] = true;
                    res["set_w"] = Math.Round(pd / 1000.0, 1);
                    return 0;
                }

                int watts;
                if (TryArgInt(args, "--watts", out watts) && watts > 0)
                {
                    if (!adjustable) { res["ok"] = false; res["error"] = "Power limit is not adjustable on this GPU."; return 1; }
                    int mw = watts * 1000;
                    string err;
                    if (!nv.SetPowerLimit(mw, out err)) { res["ok"] = false; res["error"] = err; return 1; }
                    PowerStore.SaveMw(mw);
                    res["ok"] = true;
                    res["set_w"] = watts;
                    return 0;
                }

                res["ok"] = true;
                res["adjustable"] = adjustable;
                res["now_w"] = pn > 0 ? Math.Round(pn / 1000.0, 1) : 0;
                res["default_w"] = pd > 0 ? Math.Round(pd / 1000.0, 1) : 0;
                res["min_w"] = pmin > 0 ? Math.Round(pmin / 1000.0, 1) : 0;
                res["max_w"] = pmax > 0 ? Math.Round(pmax / 1000.0, 1) : 0;
                res["saved_w"] = Math.Round(PowerStore.LoadMw() / 1000.0, 1);
                return 0;
            }
        }

        private static int CmdReapplyTask(string[] args, Dictionary<string, object> res)
        {
            if (HasFlag(args, "--enable"))
            {
                string err;
                bool ok = StartupTask.Install(out err);
                SavedCurve c = CurveStore.Load();
                if (ok) { c.Auto = true; CurveStore.Save(c); }
                res["ok"] = ok;
                if (!ok) res["error"] = err;
            }
            else if (HasFlag(args, "--disable"))
            {
                StartupTask.Remove();
                SavedCurve c = CurveStore.Load();
                c.Auto = false;
                CurveStore.Save(c);
                res["ok"] = true;
            }
            else
            {
                res["ok"] = true;
            }
            res["status"] = StartupTask.Describe();
            res["installed_exe"] = StartupTask.InstalledExe() ?? "";
            return (bool)res["ok"] ? 0 : 1;
        }

        private static int CmdTrayTask(string[] args, Dictionary<string, object> res)
        {
            if (HasFlag(args, "--enable"))
            {
                string err;
                bool ok = TrayTask.Install(out err);
                res["ok"] = ok;
                if (!ok) res["error"] = err;
            }
            else if (HasFlag(args, "--disable"))
            {
                TrayTask.Remove();
                res["ok"] = true;
            }
            else
            {
                res["ok"] = true;
            }
            res["enabled"] = TrayTask.On;
            return (bool)res["ok"] ? 0 : 1;
        }

        private static int CmdExport(string[] args, Dictionary<string, object> res)
        {
            string path = ArgVal(args, "--path");
            if (string.IsNullOrEmpty(path)) { res["ok"] = false; res["error"] = "Required: --path <file.gpulab>"; return 2; }
            string gpu = "NVIDIA GPU";
            using (var nv = new Nvml()) { if (nv.Ok) gpu = nv.Name; }
            string text = LabBackup.Export(gpu);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            res["ok"] = true;
            res["path"] = path;
            res["bytes"] = text.Length;
            return 0;
        }

        private static int CmdImport(string[] args, Dictionary<string, object> res)
        {
            if (ScanLock.HeldElsewhere())
            {
                res["ok"] = false;
                res["error"] = "Finish or stop the profile, scan or load test first.";
                return 3;
            }
            string path = ArgVal(args, "--path");
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) { res["ok"] = false; res["error"] = "Required existing file: --path <file.gpulab>"; return 2; }
            string text = LabBackup.Read(path);
            LabBackup.Parse(text);
            string staged = Path.Combine(LabPaths.Dir, LabBackup.Staged);
            File.WriteAllText(staged, text, new UTF8Encoding(false));
            string keep = LabBackup.Apply();
            res["ok"] = true;
            res["previous_backup_dir"] = keep ?? "";
            return 0;
        }

        private static int CmdResetJournal(string[] args, Dictionary<string, object> res)
        {
            string kind = (ArgVal(args, "--kind") ?? "").ToLowerInvariant();
            string filename;
            if (kind == "scan") filename = "scan-journal.txt";
            else if (kind == "memory") filename = "mem-journal.txt";
            else
            {
                res["ok"] = false;
                res["error"] = "Required: --kind <scan|memory>";
                return 2;
            }

            using (var gate = new Mutex(false, ScanLock.Name))
            {
                bool owned;
                try { owned = gate.WaitOne(ScanLock.Wait); } catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    res["ok"] = false;
                    res["error"] = "Finish or stop the profile, scan or load test first.";
                    return 3;
                }
                try
                {
                    string path = Path.Combine(LabPaths.Dir, filename);
                    if (!File.Exists(path))
                    {
                        res["ok"] = true;
                        res["file"] = filename;
                        res["message"] = "Journal did not exist; nothing to reset.";
                        return 0;
                    }
                    string stem = Path.GetFileNameWithoutExtension(filename);
                    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                    string backup = Path.Combine(LabPaths.Dir, stem + ".backup-" + stamp + ".txt");
                    File.Copy(path, backup, true);
                    File.Delete(path);
                    res["ok"] = true;
                    res["file"] = filename;
                    res["backup"] = backup;
                    return 0;
                }
                finally
                {
                    try { gate.ReleaseMutex(); } catch { }
                }
            }
        }

        private static int CmdProfile(string[] args, Dictionary<string, object> res)
        {
            bool dry = HasFlag(args, "--dryrun");
            if (!dry && IsOnBattery())
            {
                res["ok"] = false;
                res["error"] = "The PC is on battery: the GPU is held far below its normal speed, so the profile would be wrong. Plug it in first.";
                return 3;
            }

            using (var gate = new Mutex(false, ScanLock.Name))
            {
                bool owned;
                try { owned = gate.WaitOne(ScanLock.Wait); } catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    res["ok"] = false;
                    res["error"] = "Another scan, profile or load test is currently running.";
                    return 3;
                }

                int prevMem = 0;
                bool restoreMem = false;
                try
                {
                    using (var nv = new Nvml())
                    {
                        if (!nv.Ok || nv.Count > 1) { res["ok"] = false; res["error"] = "Single NVIDIA GPU required."; return 1; }
                        LabPaths.BindGpu(nv.Identity);
                        int pauseAtC = nv.PauseAtC();

                        if (!dry)
                        {
                            int mo, mmin, mmax, mbase;
                            if (NvCurve.MemOffset(out mo, out mmin, out mmax, out mbase) && mo != 0)
                            {
                                prevMem = mo;
                                if (!NvCurve.SetMemOffset(0))
                                {
                                    res["ok"] = false;
                                    res["error"] = "Could not reset memory offset before profiling: " + NvCurve.LastError;
                                    return 1;
                                }
                                restoreMem = true;
                            }
                            if (!NvCurve.ResetToStock())
                            {
                                res["ok"] = false;
                                res["error"] = "Could not reset curve to stock before profiling: " + NvCurve.LastError;
                                return 1;
                            }
                        }

                        List<Phase> phases = Profile.Plan();
                        List<CurvePoint> loadedCurve = null;
                        GlLoad gl = null;
                        CudaLoad cuda = null;
                        bool aborted = false;
                        string abortReason = null;
                        string heavySkipped = null;
                        try
                        {
                            KeepAwake.On();
                            for (int i = 0; i < phases.Count; i++)
                            {
                                Phase p = phases[i];
                                if (p.Intensity <= 0)
                                {
                                    if (gl != null) { gl.Close(); gl = null; }
                                }
                                else if (p.Name == Profile.Heavy)
                                {
                                    if (gl != null) { gl.Close(); gl = null; }
                                    string heavyErr = null;
                                    try
                                    {
                                        cuda = new CudaLoad();
                                        if (!cuda.Open() || !cuda.Prepare()) heavyErr = cuda.Error ?? cuda.LastCudaError ?? "the CUDA load would not start";
                                        else
                                        {
                                            gl = new GlLoad("GPU load · MCP profile", true);
                                            if (gl.Error != null || gl.Closed) heavyErr = gl.Error ?? "the 3D load would not start";
                                            else if (!gl.OnNvidia) heavyErr = "the 3D load ran on \"" + gl.Renderer + "\", not the NVIDIA GPU";
                                        }
                                    }
                                    catch (Exception ex) { heavyErr = ex.Message; }

                                    if (heavyErr != null)
                                    {
                                        if (gl != null) { gl.Close(); gl = null; }
                                        if (cuda != null) { cuda.Dispose(); cuda = null; }
                                        heavySkipped = heavyErr;
                                        phases.RemoveAt(i);
                                        i--;
                                        continue;
                                    }
                                    var share = new LoadFill();
                                    cuda.Duty = share.CheckDuty;
                                    gl.Intensity = share.Film;
                                    cuda.Start();
                                }
                                else
                                {
                                    if (gl == null || gl.Closed)
                                    {
                                        gl = new GlLoad("GPU load · MCP profile");
                                        if (gl.Error != null)
                                        {
                                            aborted = true;
                                            abortReason = "3D load failed: " + gl.Error;
                                            break;
                                        }
                                        if (!gl.OnNvidia)
                                        {
                                            aborted = true;
                                            abortReason = "Stopped: the load ran on \"" + gl.Renderer + "\", not the NVIDIA GPU.";
                                            break;
                                        }
                                    }
                                    gl.Intensity = p.Intensity;
                                }

                                DateTime start = Mono.Now;
                                DateTime end = start.AddSeconds(dry ? 2 : p.Seconds);
                                while (Mono.Now < end)
                                {
                                    if (gl != null && (gl.Closed || gl.Crashed || gl.Error != null))
                                    {
                                        if (p.Name == Profile.Heavy)
                                        {
                                            heavySkipped = gl.Error ?? (gl.Crashed ? "3D load crashed" : "3D load window closed");
                                            break;
                                        }
                                        aborted = true;
                                        abortReason = gl.Error ?? (gl.Crashed ? "3D load crashed" : "3D load window closed");
                                        break;
                                    }
                                    if (p.Name == Profile.Heavy && cuda != null && cuda.LastCudaError != null)
                                    {
                                        heavySkipped = cuda.LastCudaError;
                                        break;
                                    }

                                    Sample s = nv.Read();
                                    s.VoltageMv = NvCurve.VoltageMv();
                                    s.Time = DateTime.Now;
                                    s.Phase = p.Name;
                                    p.Samples.Add(s);

                                    if (!dry && p.Intensity > 0 && s.TempC >= pauseAtC)
                                    {
                                        if (p.Name == Profile.Heavy)
                                        {
                                            if ((Mono.Now - start).TotalSeconds >= p.SettleSeconds + 15) break;
                                            heavySkipped = "the GPU got too hot (" + s.TempC + " °C)";
                                            break;
                                        }
                                        aborted = true;
                                        abortReason = "Stopped: the GPU got too hot (" + s.TempC + " °C, pause limit " + pauseAtC + " °C).";
                                        break;
                                    }
                                    Thread.Sleep(500);
                                }

                                if (aborted) break;
                                if (p.Name == Profile.Heavy && heavySkipped != null)
                                {
                                    if (gl != null) { gl.Close(); gl = null; }
                                    if (cuda != null) { cuda.Dispose(); cuda = null; }
                                    phases.RemoveAt(i);
                                    i--;
                                    continue;
                                }
                                if (p.Samples.Count > 0) Profile.Summarize(p);
                                // Capture stock curve at the end of the Full phase while still under full load.
                                if (!dry && p.Name == Profile.Full && p.Samples.Count > 0 && gl != null && !gl.Closed)
                                {
                                    loadedCurve = NvCurve.Read();
                                }
                                if (p.Name == Profile.Heavy && cuda != null)
                                {
                                    cuda.Dispose();
                                    cuda = null;
                                }
                            }
                        }
                        finally
                        {
                            if (cuda != null) { cuda.Dispose(); cuda = null; }
                            if (gl != null) { gl.Close(); gl = null; }
                            KeepAwake.Off();
                        }

                        if (aborted)
                        {
                            res["ok"] = false;
                            res["error"] = abortReason;
                            return 1;
                        }

                        Phase full = phases.FirstOrDefault(x => x.Name == Profile.Full);
                        int typMv = full != null ? full.MedMv : 0;
                        int typMhz = full != null ? full.MedMhz : 0;
                        if (!dry && (typMv <= 0 || typMhz <= 0))
                        {
                            res["ok"] = false;
                            res["error"] = "Profile failed to measure valid full-load voltage/clock; profile.txt was not overwritten.";
                            return 1;
                        }

                        if (!dry && loadedCurve != null && loadedCurve.Count > 0) StockRef.Save(loadedCurve);

                        var sb = new StringBuilder();
                        sb.AppendLine("typical " + typMv + " " + typMhz + " " + DateTime.Now.ToString("s", CultureInfo.InvariantCulture));
                        foreach (Phase p in phases)
                        {
                            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "phase {0} {1} {2} {3:F1} {4} {5} {6} {7}",
                                p.Name, p.MedMhz, p.MedMv, p.MedW, p.MedTempC, p.MaxTempC, (p.MainLimit ?? "none").Replace(' ', '_'), p.MedLoadPct));
                        }
                        string pf = Path.Combine(LabPaths.Dir, dry ? "profile-dry.txt" : "profile.txt");
                        if (!dry && File.Exists(pf)) File.Copy(pf, Path.Combine(LabPaths.Dir, "profile.prev.txt"), true);
                        LabPaths.WriteAtomic(pf, sb.ToString());

                        res["ok"] = true;
                        res["dry_run"] = dry;
                        res["profile_file"] = pf;
                        res["typical_mv"] = typMv;
                        res["typical_mhz"] = typMhz;
                        if (!string.IsNullOrEmpty(heavySkipped)) res["heavy_skipped"] = heavySkipped;
                        return 0;
                    }
                }
                finally
                {
                    if (restoreMem && prevMem != 0)
                    {
                        bool holding = false;
                        try
                        {
                            GuardSignal.Hold();
                            holding = true;
                            SavedCurve c = CurveStore.Load();
                            c.Pending = true;
                            string memErr = !CurveStore.Save(c)
                                ? "gpu-curve.txt could not be written (the crash guard needs it)"
                                : (NvCurve.SetMemOffset(prevMem) ? null : NvCurve.LastError);
                            LabMark.Note();
                            if (memErr != null) res["memory_restore_error"] = memErr;
                            StartDetachedGuard();
                        }
                        finally
                        {
                            if (holding) GuardSignal.Release();
                        }
                    }
                    try { gate.ReleaseMutex(); } catch { }
                }
            }
        }

        private static int CmdScan(string[] args, Dictionary<string, object> res)
        {
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }
            bool dry = HasFlag(args, "--dryrun");
            if (!dry && IsOnBattery())
            {
                res["ok"] = false;
                res["error"] = "The PC is on battery: plug it in before scanning.";
                return 3;
            }
            string statusFile = ArgVal(args, "--status-file");
            var log = new List<string>();
            Action<string> note = s =>
            {
                lock (log)
                {
                    log.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + s);
                    if (!string.IsNullOrEmpty(statusFile))
                    {
                        try { LabPaths.WriteAtomic(statusFile, s + "\r\n"); } catch { }
                    }
                }
            };

            using (var nv = new Nvml())
            {
                if (!nv.Ok || nv.Count > 1) { res["ok"] = false; res["error"] = "Single NVIDIA GPU required."; return 1; }
                LabPaths.BindGpu(nv.Identity);
            }

            string pf = Path.Combine(LabPaths.Dir, "profile.txt");
            string[] profLines = File.Exists(pf) ? File.ReadAllLines(pf) : null;
            UsualLoad usual = UsualLoad.Parse(profLines);
            if (usual.Mv <= 0) { res["ok"] = false; res["error"] = "Profile the GPU first (profile.txt missing or empty)."; return 1; }
            int idleTempC = 0;
            if (profLines != null)
            {
                foreach (string pl in profLines)
                {
                    string[] f = pl.Split(' ');
                    if (f.Length >= 6 && f[0] == "phase" && f[1] == "Idle") Inv.TryInt(f[5], out idleTempC);
                }
            }

            List<CurvePoint> stock = StockRef.Read();
            if (stock == null || stock.Count == 0) { res["ok"] = false; res["error"] = "Could not read curve: " + NvCurve.LastError; return 1; }

            ScanRange range = LabSettings.LoadRange();
            ScanTuning tuning = LabSettings.LoadScanTuning();
            List<ScanPoint> plan = Smart.PlanScan(stock, usual.Mv, range);
            var journal = new Journal(LabPaths.Dir, dry);
            string crashMsg = journal.Replay(plan, true);
            if (!string.IsNullOrEmpty(crashMsg)) note(crashMsg);
            plan = Smart.Visible(plan);

            var engine = new ScanEngine(journal, plan)
            {
                DryRun = dry,
                StepSeconds = dry ? 2 : tuning.StepSeconds,
                ConfirmSeconds = dry ? 4 : tuning.ConfirmSeconds,
                CoarseMhz = tuning.CoarseMhz,
                MaxBelowMhz = tuning.MaxBelowMhz,
                TypicalMv = usual.Mv,
                TypicalMhz = usual.Mhz,
                IdleTempC = idleTempC,
                RangeText = (range.FromMv > 0 ? range.FromMv + " mV" : "usual - " + range.BelowUsualMv + " mV") + " to " + (range.ToMv > 0 ? range.ToMv + " mV" : "usual") + ", every " + range.StepMv + " mV",
                MaxAboveStockMhz = LabSettings.LoadMaxAboveStockMhz(),
                Usual = usual,
                MarginMhz = LabSettings.LoadMarginMhz()
            };
            bool stopRequested = false;
            engine.Status += note;
            engine.Start();
            using (var stopEv = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName))
            {
                stopEv.Reset();
                DateTime deadline = DateTime.UtcNow.AddHours(6);
                while (engine.Running && DateTime.UtcNow < deadline)
                {
                    if (stopEv.WaitOne(500))
                    {
                        stopRequested = true;
                        note("Stop requested via MCP; finishing cleanly and resetting curve to stock…");
                        engine.Stop();
                        break;
                    }
                }
                if (engine.Running && !stopRequested)
                {
                    stopRequested = true;
                    note("Scan time limit reached; stopping cleanly and resetting curve to stock…");
                    engine.Stop();
                }
                engine.Join(60000);
            }

            res["ok"] = true;
            res["dry_run"] = dry;
            res["stopped"] = stopRequested;
            res["journal"] = journal.Path;
            res["messages"] = log;
            return 0;
        }

        private static int CmdMemScan(string[] args, Dictionary<string, object> res)
        {
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }
            bool dry = HasFlag(args, "--dryrun");
            if (!dry && IsOnBattery())
            {
                res["ok"] = false;
                res["error"] = "The PC is on battery: plug it in before scanning.";
                return 3;
            }
            string statusFile = ArgVal(args, "--status-file");
            var log = new List<string>();
            Action<string> note = s =>
            {
                lock (log)
                {
                    log.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + s);
                    if (!string.IsNullOrEmpty(statusFile))
                    {
                        try { LabPaths.WriteAtomic(statusFile, s + "\r\n"); } catch { }
                    }
                }
            };

            using (var nv = new Nvml())
            {
                if (!nv.Ok || nv.Count > 1) { res["ok"] = false; res["error"] = "Single NVIDIA GPU required."; return 1; }
                LabPaths.BindGpu(nv.Identity);
            }

            var journal = new MemJournal(LabPaths.Dir, dry);
            MemTuning tuning = LabSettings.LoadMemTuning();
            var scan = new MemScan(journal)
            {
                DryRun = dry,
                Tuning = tuning,
                CoarseSeconds = dry ? MemScan.DryCoarseSeconds : tuning.CoarseSeconds,
                StepSeconds = dry ? MemScan.DryStepSeconds : tuning.StepSeconds,
                ConfirmSeconds = dry ? MemScan.DryConfirmSeconds : tuning.ConfirmSeconds
            };
            string crashMsg = journal.Replay(scan.State, true);
            if (!string.IsNullOrEmpty(crashMsg)) note(crashMsg);
            bool stopRequested = false;
            scan.Status += note;
            scan.Start();
            using (var stopEv = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName))
            {
                stopEv.Reset();
                DateTime deadline = DateTime.UtcNow.AddHours(4);
                while (scan.Running && DateTime.UtcNow < deadline)
                {
                    if (stopEv.WaitOne(500))
                    {
                        stopRequested = true;
                        note("Stop requested via MCP; finishing cleanly and resetting memory offset…");
                        scan.Stop();
                        break;
                    }
                }
                if (scan.Running && !stopRequested)
                {
                    stopRequested = true;
                    note("Memory scan time limit reached; stopping cleanly and resetting memory offset…");
                    scan.Stop();
                }
                scan.Join(60000);
            }

            res["ok"] = string.IsNullOrEmpty(scan.ResetProblem);
            res["dry_run"] = dry;
            res["stopped"] = stopRequested;
            res["journal"] = journal.Path;
            res["confirmed_mhz"] = scan.State.ConfirmedMhz;
            res["best_mhz"] = scan.State.Best();
            if (!string.IsNullOrEmpty(scan.ResetProblem)) res["error"] = scan.ResetProblem;
            res["messages"] = log;
            return (bool)res["ok"] ? 0 : 1;
        }

        private static int CmdStopScan(Dictionary<string, object> res)
        {
            try
            {
                using (EventWaitHandle stopEv = EventWaitHandle.OpenExisting(StopEventName))
                {
                    stopEv.Set();
                    res["ok"] = true;
                    res["signaled"] = true;
                    res["message"] = "Stop signal sent to running headless scan.";
                    return 0;
                }
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                res["ok"] = false;
                res["signaled"] = false;
                res["error"] = "No headless MCP scan is currently listening for stop signal.";
                return 1;
            }
        }

        private static Dictionary<string, object> SerializeSide(GameSide s)
        {
            var d = new Dictionary<string, object>();
            d["name"] = s.Name;
            d["fps"] = Math.Round(s.Fps, 1);
            d["low1_fps"] = Math.Round(s.Low1, 1);
            d["avg_mhz"] = Math.Round(s.Avg(x => x.CoreMhz), 0);
            d["avg_mv"] = Math.Round(s.Avg(x => x.VoltageMv), 0);
            d["avg_w"] = Math.Round(s.Avg(x => x.PowerW), 1);
            d["max_temp_c"] = s.MaxTemp;
            d["limits"] = s.Limits;
            return d;
        }

        private static int CmdLoadTest(string[] args, Dictionary<string, object> res)
        {
            if (IsOnBattery())
            {
                res["ok"] = false;
                res["error"] = "The PC is on battery: the GPU is held far below its normal speed. Plug it in first.";
                return 3;
            }
            string kindStr = (ArgVal(args, "--kind") ?? "benchmark").ToLowerInvariant();
            GameKind kind = GameKind.Benchmark;
            if (kindStr == "stress") kind = GameKind.Stress;
            else if (kindStr == "compare") kind = GameKind.Compare;
            int seconds;
            if (!TryArgInt(args, "--seconds", out seconds) || seconds < 0) seconds = 60;
            bool windowed = HasFlag(args, "--windowed");

            using (var gate = new Mutex(false, ScanLock.Name))
            {
                bool owned;
                try { owned = gate.WaitOne(ScanLock.Wait); } catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    res["ok"] = false;
                    res["error"] = "Another scan or load test is currently running.";
                    return 3;
                }

                CurveSwitch sw = null;
                try
                {
                    using (var nv = new Nvml())
                    {
                        if (!nv.Ok || nv.Count > 1) { res["ok"] = false; res["error"] = "Single NVIDIA GPU required."; return 1; }
                        var run = new GameRun
                        {
                            Kind = kind,
                            Full = !windowed,
                            HoldSeconds = 0,
                            StressSeconds = kind == GameKind.Stress ? seconds : 0,
                            IsSet = delegate { LabMark m = LabMark.Live(); return m == null || !m.Stock; }
                        };
                        if (kind == GameKind.Compare)
                        {
                            SavedCurve c = CurveStore.Load();
                            if (!c.HasCore && c.MemMhz == 0)
                            {
                                res["ok"] = false;
                                res["error"] = "No curve or memory offset is saved to compare against stock.";
                                return 1;
                            }
                            List<CurvePoint> stock = StockRef.Read();
                            List<ScanPoint> plan = stock != null ? CurveApply.LoadPlan(stock) : new List<ScanPoint>();
                            sw = new CurveSwitch(c, plan);
                            run.Switch = sw.To;
                            run.StartsWithMode = true;
                        }
                        try
                        {
                            run.Run(nv);
                        }
                        finally
                        {
                            if (sw != null) sw.Finish();
                        }

                        if (sw != null && !run.Dropped) LabMark.Note();

                        res["ok"] = run.Finished && run.BadChecks == 0 && !run.Dropped;
                        res["kind"] = kindStr;
                        res["finished"] = run.Finished;
                        res["stopped"] = run.Stopped;
                        res["score"] = run.Score;
                        res["ran_seconds"] = Math.Round(run.RanSeconds, 1);
                        res["checks"] = run.Checks;
                        res["wrong_pixels"] = run.WrongPixels;
                        res["bad_checks"] = run.BadChecks;
                        res["dropped"] = run.Dropped;
                        res["restore_problem"] = run.RestoreProblem ?? "";
                        res["mode"] = SerializeSide(run.Mode);
                        if (kind == GameKind.Compare) res["stock"] = SerializeSide(run.Stock);
                        return (bool)res["ok"] ? 0 : 1;
                    }
                }
                finally
                {
                    if (sw != null) sw.Finish();
                    try { gate.ReleaseMutex(); } catch { }
                }
            }
        }

        private static int CmdCheckUpdates(Dictionary<string, object> res)
        {
            UpdateInfo u = Updater.Check();
            res["ok"] = true;
            res["current_version"] = Updater.Text(Updater.Current);
            res["releases_page"] = Updater.ReleasesPage;
            if (u == null)
            {
                res["update_available"] = false;
                return 0;
            }
            res["update_available"] = u.Version > Updater.Current;
            res["latest_version"] = Updater.Text(u.Version);
            res["tag"] = u.Tag ?? "";
            res["page_url"] = u.PageUrl ?? "";
            res["asset_url"] = u.AssetUrl ?? "";
            res["sha256"] = u.Sha256 ?? "";
            res["size_bytes"] = u.Size;
            return 0;
        }

        private static int CmdPawnIoStatus(Dictionary<string, object> res)
        {
            bool missing = PawnIoSetup.Missing;
            res["ok"] = true;
            res["installed"] = !missing;
            res["missing"] = missing;
            return 0;
        }

        private static int CmdPawnIoInstall(Dictionary<string, object> res)
        {
            var msgs = new List<string>();
            string err = PawnIoSetup.Install(s => { lock (msgs) msgs.Add(s); });
            res["ok"] = string.IsNullOrEmpty(err);
            res["installed"] = !PawnIoSetup.Missing;
            res["messages"] = msgs;
            if (!string.IsNullOrEmpty(err)) res["error"] = err;
            return (bool)res["ok"] ? 0 : 1;
        }
    }
}
