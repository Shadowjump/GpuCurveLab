using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace GpuLab
{
    /// <summary>
    /// Read-only report of what the lab sees on this PC (sensors, curve, driver range, its own saved files): the thing
    /// to send along when the lab misbehaves on a GPU nobody tested. Writes nothing to the GPU. No serial numbers:
    /// the card's UUID and the PC / user name are left out.
    /// </summary>
    internal static class LabInfo
    {
        public static string Build()
        {
            var sb = new StringBuilder();
            Action<string> line = s => sb.AppendLine(s);
            line(LabPaths.AppName + " " + Assembly.GetExecutingAssembly().GetName().Version + " — GPU info (read-only report)");
            line("Windows: " + Environment.OSVersion.Version + (Environment.Is64BitOperatingSystem ? " x64" : " x86"));
            line("Power: " + System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus + ", battery " + System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus);
            line("");
            line("[NVML]");
            try
            {
                using (var nv = new Nvml())
                {
                    line("ok: " + nv.Ok + ", NVIDIA GPUs: " + nv.Count);
                    if (nv.Ok)
                    {
                        line("name: " + nv.Name);
                        line("identity readable: " + !string.IsNullOrEmpty(nv.Identity));
                        line("temperature thresholds (shutdown / slowdown / mem max / GPU max): " + string.Join(" / ", new[] { 0, 1, 2, 3 }.Select(t => { int c = nv.Threshold(t); return c > 0 ? c + " C" : "n/a"; }).ToArray()));
                        line("pause tests at: " + nv.PauseAtC() + " C");
                        line("max core clock (NVML): " + nv.MaxCoreMhz() + " MHz");
                        int pn, pd, pmin, pmax; bool settable = nv.PowerLimit(out pn, out pd, out pmin, out pmax);
                        nv.PowerLimitRaw(out pn, out pd, out pmin, out pmax);
                        Func<int, string> w = mw => mw > 0 ? (mw / 1000.0).ToString("F0") + " W" : "n/a";
                        line("power limit: now " + w(pn) + ", default " + w(pd) + ", range " + w(pmin) + " - " + w(pmax) + ", adjustable here: " + settable + ", saved by the lab: " + w(PowerStore.LoadMw()));
                        Sample s = nv.Read(); s.VoltageMv = NvCurve.VoltageMv();
                        line(string.Format("now: {0} MHz, {1} mV, {2} C, {3:F0} W (limit {4:F0} W), load {5}%, memory {6} MHz, P{7}, held back by: {8}",
                            s.CoreMhz, s.VoltageMv, s.TempC, s.PowerW, s.PowerLimitW, s.LoadPct, s.MemMhz, s.PState, Nvml.ReasonText(s.Reasons & ~0x400UL)));   // same mask as the window's tiles
                    }
                }
            }
            catch (Exception ex) { line("EXCEPTION " + ex.Message); }
            line("");
            line("[Curve (NVAPI)]");
            try
            {
                List<CurvePoint> c = NvCurve.Read();
                if (c == null || c.Count == 0) line("NOT READABLE: " + NvCurve.LastError);
                else
                {
                    int rmin, rmax; NvCurve.CoreRange(out rmin, out rmax);
                    line(string.Format("{0} points, {1}-{2} mV, top {3} MHz, edited points: {4}", c.Count, c[0].VoltageMv, c.Last().VoltageMv, c.Max(p => p.BaseMhz), c.Count(p => p.OffsetMhz != 0)));
                    line("driver core offset range: " + (rmin == 0 && rmax == 0 ? "unknown" : rmin + " .. +" + rmax + " MHz"));
                    line("perf decrease flags: " + NvCurve.PerfDecreaseText(NvCurve.PerfDecrease()));
                    int um, uc; StockRef.Usual(out um, out uc); Dictionary<int, int> loaded = StockRef.Load(); int low = Smart.ReadsLowBy(c, loaded, um, uc);
                    line("stock clocks below are as the driver gives them now: " + (low > 0 ? low + " MHz too low (the GPU is resting); the lab corrects that" : "fine") + ", read under load before: " + (loaded != null ? "yes" : "no"));
                    line("slot mV stockMHz offsetMHz");
                    foreach (CurvePoint p in c) line(p.Slot + " " + p.VoltageMv + " " + p.BaseMhz + " " + p.OffsetMhz);
                }
            }
            catch (Exception ex) { line("EXCEPTION " + ex.Message); }
            line("");
            line("[Driver details]");
            try { line("driver: " + Nvml.DriverVersion()); Nvml.RawOffsets(line); NvCurve.RawReport(line); }
            catch (Exception ex) { line("EXCEPTION " + ex.Message); }
            line("");
            line("[Lab files] " + LabPaths.Dir);
            line("scan load: heavy 3D load + checked CUDA load, as much as the clock under test holds");
            line("profile load: " + (GlLoad.UseFlat ? "flat shader (laptop GPU), " + FlatLoadForm.StoredPasses + " pass(es) per frame" : "furry donut"));
            line("scan tries up to: stock +" + LabSettings.LoadMaxAboveStockMhz() + " MHz");
            // what a scan started now would use; what earlier runs used is in their journals' OPTIONS lines
            ScanRange r = LabSettings.LoadRange();
            line("scan voltages: " + (r.FromMv > 0 ? r.FromMv + " mV" : "usual - " + r.BelowUsualMv + " mV") + " to " + (r.ToMv > 0 ? r.ToMv + " mV" : "usual") + ", every " + r.StepMv + " mV");
            line("scan tests: " + LabSettings.LoadScanTuning());
            line("memory scan: " + LabSettings.LoadMemTuning());
            line("safety margin: " + LabSettings.LoadMarginMhz() + " MHz");
            try
            {
                int mo, mmin, mmax, mbase, memC = NvCurve.MemoryTempC();   // for memory-OC (beta) reports (audit F-31)
                line("memory offset: " + (NvCurve.MemOffset(out mo, out mmin, out mmax, out mbase) ? mo.ToString("+0;-0;0") + " MHz (range " + mmin + " .. +" + mmax + ")" : "not readable (" + NvCurve.LastError + ")") + ", memory temp: " + (memC > 0 ? memC + " °C" : "not reported"));
            }
            catch (Exception ex) { line("memory: EXCEPTION " + ex.Message); }
            try
            {
                LabMark mark = LabMark.Load(), live = mark == null ? null : LabMark.Live();
                line("GPU as the lab left it: " + (mark == null ? "no record" : live == null ? "not readable" : (mark.Differs(live) ?? "yes") + (mark.Stock ? " (the lab left it at stock)" : "")));
                string t = OtherTuners.Running(); line("other tuning tools running: " + (t.Length > 0 ? t : "none of the known ones"));
            }
            catch (Exception ex) { line("outside changes: EXCEPTION " + ex.Message); }
            line("reapply task: " + StartupTask.Describe() + "; scan running elsewhere: " + ScanLock.HeldElsewhere());
            foreach (string f in new[] { "profile.txt", "load-mix.txt", "settings.txt", "view.txt", "gpu-curve.txt", "gpu-reapply.log", "scan-journal.txt", "mem-journal.txt" })
            {
                string p = Path.Combine(LabPaths.Dir, f);
                line("");
                line("--- " + f + (File.Exists(p) ? "" : " (none)"));
                if (!File.Exists(p)) continue;
                try
                {
                    string[] all;
                    using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                        all = sr.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                    if (all.Length > 400) line("(last 400 of " + all.Length + " lines)");
                    foreach (string l in all.Skip(Math.Max(0, all.Length - 400))) line(l);
                }
                catch (Exception ex) { line("could not read: " + ex.Message); }
            }
            return sb.ToString();
        }

        /// <summary>Writes the report next to the lab's data and returns its path.</summary>
        public static string Save()
        {
            string p = Path.Combine(LabPaths.Dir, "gpu-info.txt");
            File.WriteAllText(p, Build(), Encoding.UTF8);
            return p;
        }
    }
}
