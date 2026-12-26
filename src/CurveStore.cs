using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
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
        public DateTime PendingAt; // when that window began (UTC); set by Save. MinValue = not known (file of 0.3.13 or older)
        public string Note = "";   // why Auto was switched off, if the guard did it
        public int MemMhz;         // memory clock offset applied from the lab (0 = stock); reapplied with the curve
        public int Margin = Search.DefaultMarginMhz;   // safety margin the curve was applied with (missing = the old fixed 15)
        public SortedDictionary<int, int> Lowered = new SortedDictionary<int, int>();   // point editor: mV → MHz, lower only

        /// <summary>Manual overclock (LabForm.Manual.cs): Core MHz at every voltage + MemMhz, no lab curve (Mv = 0).</summary>
        public bool Manual; public int Core;
        /// <summary>For the file's mv / mhz while Core is on: M-Helper and older labs take mv &gt; 0 as "the lab has the GPU". The top of the curve.</summary>
        public int StandMv, StandMhz;
        /// <summary>The core is not stock: a lab curve or a manual offset. CurveApply.Write can write it.</summary>
        public bool HasCore { get { return Mv > 0 || Core != 0; } }

        public SavedCurve Copy()
        {
            SavedCurve c = WithFlat(Mv, Mhz, Margin, Lowered); c.Manual = Manual; c.Core = Core; c.StandMv = StandMv; c.StandMhz = StandMhz; return c;
        }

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
            // shared read: the open lab polls this file while a wake reapply may be swapping it in (audit F-17)
            try { return Parse(LabPaths.ReadLinesShared(FilePath)); }
            catch { return new SavedCurve(); }
        }

        /// <summary>null = no file.</summary>
        internal static SavedCurve Parse(string[] lines)
        {
            var c = new SavedCurve();
            try
            {
                foreach (string l in lines ?? new string[0])
                {
                    int i = l.IndexOf('='); if (i <= 0) continue;
                    string k = l.Substring(0, i).Trim(), v = l.Substring(i + 1).Trim(); bool b;
                    if (k == "mv") Inv.TryInt(v, out c.Mv);
                    else if (k == "mhz") Inv.TryInt(v, out c.Mhz);
                    else if (k == "auto") { if (bool.TryParse(v, out b)) c.Auto = b; }
                    else if (k == "pending") { if (bool.TryParse(v, out b)) c.Pending = b; }
                    else if (k == "pendingat") { DateTime t; if (DateTime.TryParseExact(v, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) c.PendingAt = t.ToUniversalTime(); }
                    else if (k == "note") c.Note = v;
                    else if (k == "memmhz") Inv.TryInt(v, out c.MemMhz);
                    else if (k == "manual") { if (bool.TryParse(v, out b)) c.Manual = b; }
                    else if (k == "coremhz") Inv.TryInt(v, out c.Core);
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
            if (!c.Manual) c.Core = 0; else { c.StandMv = c.Mv; c.StandMhz = c.Mhz; c.Mv = c.Mhz = 0; }
            return c;
        }

        public static bool Save(SavedCurve c)
        {
            try
            {
                // The first save of a guard window stamps it; a later save inside the window keeps that time.
                if (!c.Pending) c.PendingAt = DateTime.MinValue;
                else if (c.PendingAt == DateTime.MinValue) c.PendingAt = DateTime.UtcNow;
                LabPaths.WriteAtomic(FilePath, Text(c));   // flushed to disk before the curve is written; never half-written (N-11)
                return true;
            }
            catch { return false; }
        }

        internal static string Text(SavedCurve c)
        {
            Func<int, string> n = v => v.ToString(CultureInfo.InvariantCulture);   // read back invariant too (audit F-15)
            return "mv=" + n(c.Manual ? c.StandMv : c.Mv) + "\r\nmhz=" + n(c.Manual ? c.StandMhz : c.Mhz) + "\r\nauto=" + c.Auto + "\r\npending=" + c.Pending + "\r\nnote=" + (c.Note ?? "") + "\r\nmemmhz=" + n(c.MemMhz) +
                "\r\nmargin=" + n(c.Margin) + "\r\nlowered=" + string.Join(",", c.Lowered.Select(e => n(e.Key) + ":" + n(e.Value)).ToArray()) + "\r\n" +
                (c.Manual ? "manual=True\r\ncoremhz=" + n(c.Core) + "\r\n" : "") + (c.PendingAt != DateTime.MinValue ? "pendingat=" + c.PendingAt.ToString("o", CultureInfo.InvariantCulture) + "\r\n" : "");
        }

        /// <summary>Ends the guard window (clean close, shutdown, or 60 s passed).</summary>
        public static void ClearPending()
        {
            SavedCurve c = Load();
            if (c.Pending) { c.Pending = false; Save(c); }
        }

        /// <summary>The guard window that is still open was ended by a normal shutdown or restart, not by a crash. The
        /// startup task runs as SYSTEM, where Windows does not reliably announce a shutdown (SessionEnding), so a restart
        /// within 60 s of signing in would look like a crash and switch reapply off.</summary>
        public static bool EndedByShutdown(SavedCurve c) { return c.Pending && c.PendingAt != DateTime.MinValue && FirstIsShutdown(StartsAndStops(c.PendingAt)); }

        /// <summary>ids: Kernel-General events since the window began, oldest first. Every start of Windows logs 12, a normal
        /// shutdown 13 before it. After a crash 12 comes first, also when a normal shutdown followed later.</summary>
        internal static bool FirstIsShutdown(IEnumerable<int> ids) { return ids.FirstOrDefault() == 13; }

        /// <summary>Empty when the log can't be read: that counts as a crash, the safe side.</summary>
        internal static List<int> StartsAndStops(DateTime sinceUtc)
        {
            var ids = new List<int>();
            try
            {
                string q = "*[System[Provider[@Name='Microsoft-Windows-Kernel-General'] and (EventID=12 or EventID=13) and TimeCreated[@SystemTime>='" +
                    sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + "']]]";
                using (var r = new EventLogReader(new EventLogQuery("System", PathType.LogName, q)))
                    for (EventRecord e; ids.Count < 2 && (e = r.ReadEvent()) != null; ) using (e) ids.Add(e.Id);
            }
            catch { ids.Clear(); }
            return ids;
        }
    }

    /// <summary>
    /// stock-curve.txt: the stock clocks as the driver gave them while the GPU was under full load (profile, scan, a game). At
    /// rest some GPUs report a curve ~200 MHz lower (Smart.ReadsLowBy). Everything that plans, shows or writes a curve
    /// corrects the reading with this file.
    /// </summary>
    internal static class StockRef
    {
        public static string FilePath { get { return Path.Combine(LabPaths.Dir, "stock-curve.txt"); } }
        private static Dictionary<int, int> _read; private static DateTime _stamp;

        public static Dictionary<int, int> Load()
        {
            try
            {
                if (!File.Exists(FilePath)) { _read = null; _stamp = DateTime.MinValue; return null; }
                DateTime t = File.GetLastWriteTimeUtc(FilePath);
                if (t != _stamp)
                {
                    var d = new Dictionary<int, int>();
                    foreach (string l in LabPaths.ReadLinesShared(FilePath) ?? new string[0])
                    {
                        string[] f = l.Split(' '); int slot, mhz;
                        if (f.Length == 3 && Inv.TryInt(f[0], out slot) && Inv.TryInt(f[2], out mhz) && mhz > 0) d[slot] = mhz;
                    }
                    _read = d.Count > 0 ? d : null; _stamp = t;
                }
                return _read;
            }
            catch { return null; }
        }

        /// <summary>Call only with a curve read under full load. Its offsets don't matter: the stock clocks are kept.</summary>
        public static bool Save(List<CurvePoint> underLoad)
        {
            if (underLoad == null || underLoad.Count == 0) return false;
            try { LabPaths.WriteAtomic(FilePath, "slot mV stockMHz\r\n" + string.Join("\r\n", underLoad.Select(p => p.Slot + " " + p.VoltageMv + " " + p.BaseMhz).ToArray()) + "\r\n"); return true; }
            catch { return false; }
        }

        /// <summary>The profile's usual full-load point, 0 / 0 = not profiled.</summary>
        public static void Usual(out int mv, out int mhz)
        {
            mv = mhz = 0;
            try
            {
                UsualLoad u = UsualLoad.Parse(LabPaths.ReadLinesShared(Path.Combine(LabPaths.Dir, "profile.txt")));
                mv = u.Mv; mhz = u.Mhz;
            }
            catch { }
        }

        /// <summary>The curve on the GPU now, a too low reading corrected. Null = not readable (NvCurve.LastError).</summary>
        public static List<CurvePoint> Read() { int low; return Read(out low); }

        /// <param name="lowBy">how many MHz too low the driver's own answer was, 0 = fine</param>
        public static List<CurvePoint> Read(out int lowBy)
        {
            List<CurvePoint> c = NvCurve.Read();
            int mv, mhz; Usual(out mv, out mhz);
            Dictionary<int, int> loaded = Load();
            lowBy = Smart.ReadsLowBy(c, loaded, mv, mhz);
            return lowBy == 0 ? c : Smart.Lift(c, loaded, mv, mhz);
        }
    }

    /// <summary>The one way a flat curve is written: the Apply button and the startup reapply both go through here.</summary>
    internal static class CurveApply
    {

        /// <summary>The scan plan with its proofs, rebuilt from profile.txt + the journal (read-only: no crash resolve).</summary>
        public static List<ScanPoint> LoadPlan(List<CurvePoint> stock)
        {
            int typMv, typMhz; StockRef.Usual(out typMv, out typMhz);
            List<ScanPoint> plan = Smart.PlanScan(stock, typMv, LabSettings.LoadRange());
            try { new Journal(LabPaths.Dir, false).Replay(plan, false); } catch { }
            return Smart.Visible(plan);
        }

        /// <summary>
        /// Flat curve c.Mhz from c.Mv up, built on the stock curve as it is right now (its clocks move ~20 MHz with
        /// temperature; a resting GPU's too low reading is corrected, StockRef), with the margin and the hand-lowered points it was applied with: Apply, the startup / wake
        /// reapply and the put-back after a memory scan all build the same curve. Read back and checked. False = nothing
        /// applied, the curve is stock, 'problem' says why. 'plan' null = load it.
        /// </summary>
        public static int LowBy;   // the last Write's stock reading was this many MHz too low and was corrected (0 = fine)

        public static bool Write(SavedCurve c, List<ScanPoint> plan, out string problem)
        {
            if (c.Core != 0) return WriteCore(c.Core, out problem);
            int mv = c.Mv, mhz = c.Mhz;
            problem = null;
            if (!NvCurve.ResetToStock()) { problem = "could not write the curve: " + NvCurve.LastError; return false; }
            Thread.Sleep(300);
            List<CurvePoint> stock = StockRef.Read(out LowBy);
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
            string e;
            if (!Cap(back, mv, mhz, cap, out e))
            {
                problem = string.Format("this flat clock is more than {0} MHz under the top of the curve, so it needs a GPU clock cap, and {1}", -rmin, e);
                NvCurve.ResetToStock(); return false;
            }
            LabMark.Note();
            return true;
        }

        /// <summary>Manual overclock: the same offset at every voltage, no clock cap. Read back and checked. False = the curve is stock.</summary>
        private static bool WriteCore(int mhz, out string problem)
        {
            problem = null; LowBy = 0; int min, max; NvCurve.CoreRange(out min, out max);
            if (max > 0 && (mhz < min || mhz > max)) { problem = string.Format("the driver allows {0:+0;-0} to {1:+0;-0} MHz", min, max); NvCurve.ResetToStock(); return false; }
            if (!NvCurve.ResetToStock()) { problem = "could not write the curve: " + NvCurve.LastError; return false; }
            Thread.Sleep(300);
            List<CurvePoint> stock = NvCurve.Read(); if (stock == null || stock.Count == 0) { problem = "could not read the stock curve back: " + NvCurve.LastError; return false; }
            if (!NvCurve.WriteOffsets(stock.ToDictionary(p => p.Slot, p => mhz), true)) { problem = NvCurve.LastError; NvCurve.ResetToStock(); return false; }
            Thread.Sleep(200);
            List<CurvePoint> back = NvCurve.Read(); CurvePoint bad = back == null ? null : back.FirstOrDefault(p => Math.Abs(p.OffsetMhz - mhz) > 1);
            if (back == null || back.Count == 0 || bad != null) { problem = bad == null ? "could not read the curve back" : string.Format("the driver did not accept the offset (asked {0:+0;-0}, it shows {1:+0;-0;0} MHz at {2} mV)", mhz, bad.OffsetMhz, bad.VoltageMv); NvCurve.ResetToStock(); return false; }
            LabMark.Note(); return true;
        }

        /// <summary>
        /// Caps the GPU clock at the flat clock. Every lab curve gets it, not only one whose top the offsets can't pull down
        /// ('needed'): the stock clocks under the offsets drift apart with temperature, so the "flat" part ends up a clock step
        /// or two higher at the top, and the GPU goes to that highest clock and its voltage (issue 3, RTX 3050 laptop: 1417 MHz
        /// at 693 mV, 1432 at 1043, and it sat at 1043 mV). Not needed = best effort: a card that refuses caps runs as before.
        /// The cap is never under the clock the anchor really got, or the GPU would fall to the point below it.
        /// </summary>
        public static bool Cap(List<CurvePoint> curve, int mv, int mhz, bool needed, out string error)
        {
            if (needed) return Nvml.LockMaxClock(mhz, out error);
            CurvePoint a = curve == null ? null : Smart.Anchor(curve, mv);
            Nvml.LockMaxClock(CapMhz(a, mhz), out error);
            return true;
        }

        /// <summary>The flat clock, or the anchor's own when that came out up to two clock steps higher.</summary>
        internal static int CapMhz(CurvePoint anchor, int mhz)
        {
            return anchor != null && anchor.FreqMhz > mhz && anchor.FreqMhz <= mhz + 2 * Search.FineMhz ? anchor.FreqMhz : mhz;
        }
    }

    /// <summary>
    /// gpu-live.txt: the core offsets and the memory offset as the lab last left them ON THE GPU, stock included. gpu-curve.txt
    /// can't tell that: it is what should come back at startup, and it keeps the curve while a scan or a restart has the GPU at
    /// stock. Offsets only, never clocks: those move with temperature under an untouched curve. No file = nothing to compare.
    /// </summary>
    internal sealed class LabMark
    {
        public readonly SortedDictionary<int, int> Core = new SortedDictionary<int, int>();   // slot -> MHz, only points that are not stock
        public int Mem; public bool MemKnown;

        public static string FilePath { get { return Path.Combine(LabPaths.Dir, "gpu-live.txt"); } }
        public bool Stock { get { return Core.Count == 0 && Mem == 0; } }

        /// <summary>What the GPU has now, null = the curve can't be read (GPU asleep, driver restarting).</summary>
        public static LabMark Live()
        {
            List<CurvePoint> c = NvCurve.Read();
            if (c == null || c.Count == 0) return null;
            var m = new LabMark();
            foreach (CurvePoint p in c) if (p.OffsetMhz != 0) m.Core[p.Slot] = p.OffsetMhz;
            int mn, mx, bs; m.MemKnown = NvCurve.MemOffset(out m.Mem, out mn, out mx, out bs);
            if (!m.MemKnown) m.Mem = 0;
            return m;
        }

        /// <summary>Call after everything the lab writes to the GPU and leaves there.</summary>
        public static void Note() { try { LabMark m = Live(); if (m != null) LabPaths.WriteAtomic(FilePath, m.ToString()); } catch { } }

        public override string ToString()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return "core=" + string.Join(",", Core.Select(e => e.Key.ToString(inv) + ":" + e.Value.ToString(inv)).ToArray()) + "\r\n" + (MemKnown ? "mem=" + Mem.ToString(inv) + "\r\n" : "");
        }

        public static LabMark Parse(string[] lines)
        {
            if (lines == null) return null;
            var m = new LabMark(); bool core = false;
            foreach (string l in lines)
                if (l.StartsWith("core=", StringComparison.Ordinal))
                {
                    core = true;
                    foreach (string e in l.Substring(5).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] f = e.Split(':'); int slot, mhz;
                        if (f.Length != 2 || !Inv.TryInt(f[0], out slot) || !Inv.TryInt(f[1], out mhz)) return null;
                        m.Core[slot] = mhz;
                    }
                }
                else if (l.StartsWith("mem=", StringComparison.Ordinal)) m.MemKnown = Inv.TryInt(l.Substring(4), out m.Mem);
            return core ? m : null;
        }

        private static LabMark _read; private static DateTime _stamp;
        /// <summary>The saved mark, null = none. Read again only when the file changed.</summary>
        public static LabMark Load()
        {
            try
            {
                if (!File.Exists(FilePath)) { _read = null; _stamp = DateTime.MinValue; return null; }
                DateTime t = File.GetLastWriteTimeUtc(FilePath);
                if (t != _stamp) { _read = Parse(LabPaths.ReadLinesShared(FilePath)); _stamp = t; }
                return _read;
            }
            catch { return null; }
        }

        public bool SameCore(IEnumerable<KeyValuePair<int, int>> offsets)
        {
            var o = new Dictionary<int, int>(); foreach (KeyValuePair<int, int> e in offsets) if (e.Value != 0) o[e.Key] = e.Value;
            Func<IDictionary<int, int>, int, int> at = (d, k) => { int v; return d.TryGetValue(k, out v) ? v : 0; };
            return Core.Keys.Concat(o.Keys).All(k => Math.Abs(at(Core, k) - at(o, k)) <= 1);
        }

        /// <summary>Null = the GPU is as the lab left it; else what is different, in a few words.</summary>
        public string Differs(LabMark live)
        {
            var p = new List<string>();
            if (!SameCore(live.Core)) p.Add(live.Core.Count == 0 ? "curve back to stock" : "another curve");
            if (MemKnown && live.MemKnown && Math.Abs(Mem - live.Mem) > 1) p.Add(string.Format("memory {0:+0;-0;0} MHz, not {1:+0;-0;0}", live.Mem, Mem));
            return p.Count == 0 ? null : string.Join(", ", p.ToArray());
        }
    }

    /// <summary>Other programs that set GPU clocks and are running now. Only a hint: they may run for their overlay or fans. The
    /// NVIDIA app is left out (it runs on nearly every PC), and M-Helper steps aside by itself.</summary>
    internal static class OtherTuners
    {
        private static readonly string[,] Known = { { "MSIAfterburner", "MSI Afterburner" }, { "PrecisionX_x64", "EVGA Precision X1" }, { "GPUTweakIII", "ASUS GPU Tweak III" }, { "FireStorm", "ZOTAC FireStorm" } };

        /// <summary>"MSI Afterburner", "" = none found.</summary>
        public static string Running()
        {
            var l = new List<string>();
            for (int i = 0; i < Known.GetLength(0); i++)
                try
                {
                    System.Diagnostics.Process[] ps = System.Diagnostics.Process.GetProcessesByName(Known[i, 0]);
                    if (ps.Length > 0) l.Add(Known[i, 1]);
                    foreach (System.Diagnostics.Process p in ps) p.Dispose();
                }
                catch { }
            return string.Join(", ", l.ToArray());
        }

        /// <summary>A paragraph for a question the lab asks anyway, "" = nothing to say.</summary>
        public static string Hint()
        {
            string r = Running();
            return r.Length == 0 ? "" : "\n\nRunning now: " + r + ". Make sure its clock, memory and voltage settings are at stock and it does not apply a profile meanwhile.";
        }
    }
}
