using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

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

        public static int Run(string[] args)
        {
            string outPath = ArgVal(args, "--out");
            int idx = Array.IndexOf(args, "--cli");
            string cmd = (idx >= 0 && idx + 1 < args.Length) ? args[idx + 1].ToLowerInvariant() : "";
            var res = new Dictionary<string, object>();
            int rc = 0;

            try
            {
                if (cmd != "help" && cmd != "live" && cmd != "curve-read" && cmd != "info" && cmd != "stop-scan" && cmd != "check-updates" && cmd != "pawnio-status")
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
                            "tray-task", "export", "import", "profile", "scan", "mem-scan",
                            "stop-scan", "load-test", "check-updates", "pawnio-status", "pawnio-install"
                        };
                        break;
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
            if (!tested && !force)
            {
                res["ok"] = false;
                res["tested"] = false;
                res["error"] = string.Format("{0} MHz @ {1} mV is NOT proven by the scan. Pass --force to override.", mhz, mv);
                return 4;
            }

            SavedCurve c = CurveStore.Load();
            c.Manual = false;
            c.Core = 0;
            c.Mv = mv;
            c.Mhz = mhz;
            c.Margin = margin;
            c.Lowered = lowered;

            string problem;
            if (!CurveApply.Write(c, plan, out problem))
            {
                res["ok"] = false;
                res["error"] = problem;
                return 1;
            }
            if (HasFlag(args, "--auto"))
            {
                string terr;
                bool tok = StartupTask.Install(out terr);
                c.Auto = tok;
                res["reapply_task_ok"] = tok;
                if (!tok) res["reapply_task_error"] = terr;
            }
            else if (HasFlag(args, "--no-auto"))
            {
                StartupTask.Remove();
                c.Auto = false;
                res["reapply_task_ok"] = true;
            }
            c.Pending = false;
            c.Note = "";
            CurveStore.Save(c);

            res["ok"] = true;
            res["mv"] = mv;
            res["mhz"] = mhz;
            res["margin_mhz"] = margin;
            res["tested"] = tested;
            res["low_by_corrected_mhz"] = CurveApply.LowBy;
            res["auto_reapply"] = c.Auto;
            return 0;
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
            int memMhz;
            bool hasMem = TryArgInt(args, "--mem-mhz", out memMhz);
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }

            List<CurvePoint> cur = NvCurve.Read();
            int standMv = (cur != null && cur.Count > 0) ? cur.Last().VoltageMv : 0;
            int standMhz = (cur != null && cur.Count > 0) ? cur.Last().BaseMhz : 0;

            int prevMem = 0, mmin = 0, mmax = 0, mbase = 0;
            bool hadPrevMem = NvCurve.MemOffset(out prevMem, out mmin, out mmax, out mbase);

            SavedCurve c = CurveStore.Load();
            c.Manual = true;
            c.Core = coreMhz;
            c.StandMv = standMv;
            c.StandMhz = standMhz;
            c.Mv = 0;
            c.Mhz = 0;
            if (hasMem) c.MemMhz = memMhz;

            if (hasMem)
            {
                if (!NvCurve.SetMemOffset(memMhz))
                {
                    res["ok"] = false;
                    res["error"] = "Memory offset failed: " + NvCurve.LastError;
                    return 1;
                }
            }

            if (coreMhz != 0)
            {
                string problem;
                if (!CurveApply.Write(c, null, out problem))
                {
                    if (hasMem && hadPrevMem) NvCurve.SetMemOffset(prevMem);
                    res["ok"] = false;
                    res["error"] = problem;
                    return 1;
                }
            }
            else
            {
                NvCurve.ResetToStock();
                LabMark.Note();
            }

            if (HasFlag(args, "--auto"))
            {
                string terr;
                bool tok = StartupTask.Install(out terr);
                c.Auto = tok;
                res["reapply_task_ok"] = tok;
                if (!tok) res["reapply_task_error"] = terr;
            }
            else if (HasFlag(args, "--no-auto"))
            {
                StartupTask.Remove();
                c.Auto = false;
                res["reapply_task_ok"] = true;
            }

            c.Pending = false;
            c.Note = "";
            CurveStore.Save(c);

            res["ok"] = true;
            res["core_offset_mhz"] = coreMhz;
            res["mem_offset_mhz"] = c.MemMhz;
            res["auto_reapply"] = c.Auto;
            return 0;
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

            if (!NvCurve.SetMemOffset(memMhz))
            {
                res["ok"] = false;
                res["error"] = "Memory offset failed: " + NvCurve.LastError;
                return 1;
            }

            SavedCurve c = CurveStore.Load();
            c.MemMhz = memMhz;
            bool coreOk = true;
            if (c.HasCore)
            {
                string problem;
                coreOk = CurveApply.Write(c, null, out problem);
                res["core_reapply_ok"] = coreOk;
                if (!coreOk) res["core_reapply_error"] = problem;
            }
            CurveStore.Save(c);
            LabMark.Note();

            res["ok"] = coreOk;
            res["mem_offset_mhz"] = memMhz;
            return coreOk ? 0 : 1;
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

        private static int CmdProfile(string[] args, Dictionary<string, object> res)
        {
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }
            bool dry = HasFlag(args, "--dryrun");
            using (var nv = new Nvml())
            {
                if (!nv.Ok || nv.Count > 1) { res["ok"] = false; res["error"] = "Single NVIDIA GPU required."; return 1; }
                LabPaths.BindGpu(nv.Identity);
                if (!dry) NvCurve.ResetToStock();

                List<Phase> phases = Profile.Plan();
                GlLoad gl = null;
                bool aborted = false;
                string abortReason = null;
                bool savedStockUnderLoad = false;
                try
                {
                    KeepAwake.On();
                    gl = new GlLoad("GPU Profile · MCP headless", true);
                    foreach (Phase p in phases)
                    {
                        gl.Intensity = p.Intensity;
                        DateTime start = Mono.Now;
                        DateTime end = start.AddSeconds(dry ? 2 : p.Seconds);
                        while (Mono.Now < end)
                        {
                            if (gl.Closed || gl.Crashed || gl.Error != null)
                            {
                                aborted = true;
                                abortReason = gl.Error ?? (gl.Crashed ? "3D load crashed" : "3D load window closed");
                                break;
                            }
                            Sample s = nv.Read();
                            s.VoltageMv = NvCurve.VoltageMv();
                            s.Time = DateTime.Now;
                            p.Samples.Add(s);
                            // Save stock curve only while GPU is actually under full load (not idle).
                            if (!dry && !savedStockUnderLoad && p.Name == Profile.Full && (Mono.Now - start).TotalSeconds >= 20 && s.LoadPct >= 80)
                            {
                                List<CurvePoint> loadedCurve = NvCurve.Read();
                                if (loadedCurve != null && loadedCurve.Count > 0 && StockRef.Save(loadedCurve))
                                {
                                    savedStockUnderLoad = true;
                                }
                            }
                            Thread.Sleep(500);
                        }
                        if (aborted) break;
                        if (p.Samples.Count > 0) Profile.Summarize(p);
                    }
                }
                finally
                {
                    if (gl != null) gl.Close();
                    KeepAwake.Off();
                }

                if (aborted)
                {
                    res["ok"] = false;
                    res["error"] = "Profile aborted: " + abortReason;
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
                return 0;
            }
        }

        private static int CmdScan(string[] args, Dictionary<string, object> res)
        {
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }
            bool dry = HasFlag(args, "--dryrun");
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
                engine.Join(30000);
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
                scan.Join(30000);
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
            if (ScanLock.HeldElsewhere()) { res["ok"] = false; res["error"] = "A scan is currently running."; return 3; }
            string kindStr = (ArgVal(args, "--kind") ?? "benchmark").ToLowerInvariant();
            GameKind kind = GameKind.Benchmark;
            if (kindStr == "stress") kind = GameKind.Stress;
            else if (kindStr == "compare") kind = GameKind.Compare;
            int seconds;
            if (!TryArgInt(args, "--seconds", out seconds) || seconds < 0) seconds = 60;
            bool windowed = HasFlag(args, "--windowed");

            using (var nv = new Nvml())
            {
                if (!nv.Ok || nv.Count > 1) { res["ok"] = false; res["error"] = "Single NVIDIA GPU required."; return 1; }
                var run = new GameRun
                {
                    Kind = kind,
                    Full = !windowed,
                    HoldSeconds = 0,
                    StressSeconds = kind == GameKind.Stress ? seconds : 0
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
                    var sw = new CurveSwitch(c, plan);
                    run.Switch = sw.To;
                    run.StartsWithMode = true;
                }
                run.Run(nv);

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
