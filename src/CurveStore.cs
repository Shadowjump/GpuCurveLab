using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace GpuLab
{
    /// <summary>The curve last applied from the lab, kept so it can be put back after a reboot / wake.</summary>
    internal sealed class SavedCurve
    {
        public int Mv, Mhz;        // what Apply was pressed with; Mv = 0: nothing applied
        public bool Auto;          // reapply at startup / wake (the scheduled task exists only while this is on)
        public bool Pending;       // an apply is inside its 60 s crash-guard window
        public string Note = "";   // why Auto was switched off, if the guard did it
        public int MemMhz;         // memory clock offset applied from the lab (0 = stock); reapplied with the curve
        public int Margin = Search.DefaultMarginMhz;   // safety margin the curve was applied with (missing = the old fixed 15)
        public SortedDictionary<int, int> Lowered = new SortedDictionary<int, int>();   // point editor: mV → MHz, lower only

        /// <summary>A copy of the curve part (what CurveApply.Write builds from), for a new Apply.</summary>
        public SavedCurve WithFlat(int mv, int mhz, int margin, IDictionary<int, int> lowered)
        {
            var c = new SavedCurve { Mv = mv, Mhz = mhz, Auto = Auto, Pending = Pending, Note = Note, MemMhz = MemMhz, Margin = margin };
            if (lowered != null) foreach (KeyValuePair<int, int> e in lowered) c.Lowered[e.Key] = e.Value;
            return c;
        }
    }

    /// <summary>
    /// gpu-curve.txt in the lab folder. Crash guard: Pending is written BEFORE the
    /// curve and cleared 60 s later (or on a clean close / shutdown). If it is still set at the next reapply, the PC died
    /// inside that window: Auto is switched off instead of applying the same curve again.
    /// </summary>
    internal static class CurveStore
    {
        public const int GuardSeconds = 60;
        public static string FilePath { get { return Path.Combine(LabPaths.Dir, "gpu-curve.txt"); } }

        public static SavedCurve Load()
        {
            var c = new SavedCurve();
            try
            {
                if (!File.Exists(FilePath)) return c;
                // shared read: the open lab polls this file while a wake reapply may be swapping it in (audit F-17)
                foreach (string l in LabPaths.ReadLinesShared(FilePath) ?? new string[0])
                {
                    int i = l.IndexOf('='); if (i <= 0) continue;
                    string k = l.Substring(0, i).Trim(), v = l.Substring(i + 1).Trim(); bool b;
                    if (k == "mv") Inv.TryInt(v, out c.Mv);
                    else if (k == "mhz") Inv.TryInt(v, out c.Mhz);
                    else if (k == "auto") { if (bool.TryParse(v, out b)) c.Auto = b; }
                    else if (k == "pending") { if (bool.TryParse(v, out b)) c.Pending = b; }
                    else if (k == "note") c.Note = v;
                    else if (k == "memmhz") Inv.TryInt(v, out c.MemMhz);
                    else if (k == "margin") { int m; if (Inv.TryInt(v, out m)) c.Margin = Search.ClampMargin(m); }
                    else if (k == "lowered")
                        foreach (string e in v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string[] f = e.Split(':'); int pmv, pmhz;
                            if (f.Length == 2 && Inv.TryInt(f[0], out pmv) && Inv.TryInt(f[1], out pmhz) && pmv > 0 && pmhz > 0) c.Lowered[pmv] = pmhz;
                        }
                }
            }
            catch { }
            return c;
        }

        public static bool Save(SavedCurve c)
        {
            try
            {
                Func<int, string> n = v => v.ToString(System.Globalization.CultureInfo.InvariantCulture);   // read back invariant too (audit F-15)
                string text = "mv=" + n(c.Mv) + "\r\nmhz=" + n(c.Mhz) + "\r\nauto=" + c.Auto + "\r\npending=" + c.Pending + "\r\nnote=" + (c.Note ?? "") + "\r\nmemmhz=" + n(c.MemMhz) +
                    "\r\nmargin=" + n(c.Margin) + "\r\nlowered=" + string.Join(",", c.Lowered.Select(e => n(e.Key) + ":" + n(e.Value)).ToArray()) + "\r\n";
                LabPaths.WriteAtomic(FilePath, text);   // flushed to disk before the curve is written; never half-written (N-11)
                return true;
            }
            catch { return false; }
        }

        /// <summary>Ends the guard window (clean close, shutdown, or 60 s passed).</summary>
        public static void ClearPending()
        {
            SavedCurve c = Load();
            if (c.Pending) { c.Pending = false; Save(c); }
        }
    }

    /// <summary>The one way a flat curve is written: the Apply button and the startup reapply both go through here.</summary>
    internal static class CurveApply
    {

        /// <summary>The scan plan with its proofs, rebuilt from profile.txt + the journal (read-only: no crash resolve).</summary>
        public static List<ScanPoint> LoadPlan(List<CurvePoint> stock)
        {
            int typMv = 0, typMhz = 0;
            try
            {
                string pf = Path.Combine(LabPaths.Dir, "profile.txt");
                if (File.Exists(pf))
                    foreach (string l in File.ReadAllLines(pf))
                    { string[] f = l.Split(' '); if (f[0] == "typical" && f.Length >= 3) { Inv.TryInt(f[1], out typMv); Inv.TryInt(f[2], out typMhz); } }
            }
            catch { }
            List<ScanPoint> plan = Smart.PlanScan(stock, typMv, LabSettings.LoadBelowUsualMv(), true);
            try { new Journal(LabPaths.Dir, false).Replay(plan, false); } catch { }
            return Smart.Visible(plan, LabSettings.LoadFineVolts());
        }

        /// <summary>
        /// Flat curve c.Mhz from c.Mv up, built on the stock curve as it is right now (its clocks move ~20 MHz with
        /// temperature), with the margin and the hand-lowered points it was applied with: Apply, the startup / wake
        /// reapply and the put-back after a memory scan all build the same curve. Read back and checked. False = nothing
        /// applied, the curve is stock, 'problem' says why. 'plan' null = load it.
        /// </summary>
        public static bool Write(SavedCurve c, List<ScanPoint> plan, out string problem)
        {
            int mv = c.Mv, mhz = c.Mhz;
            problem = null;
            if (!NvCurve.ResetToStock()) { problem = "could not write the curve: " + NvCurve.LastError; return false; }
            Thread.Sleep(300);
            List<CurvePoint> stock = NvCurve.Read();
            if (stock == null || stock.Count == 0 || stock.Any(p => p.OffsetMhz != 0)) { problem = "could not read the stock curve back: " + NvCurve.LastError; return false; }
            if (plan == null) plan = LoadPlan(stock);
            CurvePoint anchor = Smart.Anchor(stock, mv);
            Dictionary<int, int> offsets = Smart.Flatten(stock, mv, mhz, plan, c.Margin, c.Lowered);
            if (anchor == null || offsets.Count == 0) { problem = "the curve has no point at or below " + mv + " mV"; return false; }
            int rmin, rmax; NvCurve.CoreRange(out rmin, out rmax);
            // The driver's offsets stop at -1000 MHz: a flat clock far under the top of the curve leaves the top points
            // above it (still below their own stock clocks), and a GPU clock cap at the flat clock keeps them unused.
            bool cap = Smart.Clamp(offsets, rmin, rmax) && Smart.AboveFlat(stock, offsets, mhz);
            if (!NvCurve.WriteOffsets(offsets, true)) { problem = NvCurve.LastError; NvCurve.ResetToStock(); return false; }
            Thread.Sleep(200);
            List<CurvePoint> back = NvCurve.Read();
            CurvePoint a = back == null ? null : back.FirstOrDefault(p => p.Slot == anchor.Slot);
            if (a == null || Math.Abs(a.OffsetMhz - offsets[anchor.Slot]) > 1)
            {
                problem = string.Format("the driver did not accept the offset (asked {0:+0;-0}, it shows {1:+0;-0} MHz)", offsets[anchor.Slot], a == null ? 0 : a.OffsetMhz);
                NvCurve.ResetToStock(); return false;
            }
            if (cap)
            {
                string e;
                if (!Nvml.LockMaxClock(mhz, out e))
                {
                    problem = string.Format("this flat clock is more than {0} MHz under the top of the curve, so it needs a GPU clock cap, and {1}", -rmin, e);
                    NvCurve.ResetToStock(); return false;
                }
            }
            return true;
        }
    }
}
