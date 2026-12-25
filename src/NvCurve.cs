using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace GpuLab
{
    /// <summary>One V/F curve point (core clock domain, voltage-based, editable).</summary>
    internal sealed class CurvePoint
    {
        public int Slot;          // slot index in the driver's 255-slot table
        public int VoltageMv;     // anchor voltage
        public int FreqMhz;       // effective clock (base + offset)
        public int OffsetMhz;     // current offset from the control table
        public int BaseMhz { get { return FreqMhz - OffsetMhz; } }
    }

    /// <summary>
    /// Private NVAPI V/F curve ("ClkVfPoints"), the API behind curve editors. Layouts: LACT nvapi.rs, PenguinBurner,
    /// simple-nvidia-undervolt, nvcurve, vfctl (cross-checked; see CHANGELOG). Raw buffers with byte offsets.
    /// Units: kHz / µV in the driver, MHz / mV here. Writes need admin and are lost on reboot / driver reset.
    /// </summary>
    internal static class NvCurve
    {
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr QueryInterface(uint id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_Init();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_Enum([Out] IntPtr[] handles, out int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_Buf(IntPtr h, IntPtr buf);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_UInt(IntPtr h, out uint v);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)] private delegate int D_Name(IntPtr h, StringBuilder name);

        private const uint ID_Initialize = 0x0150E828, ID_Enum = 0xE5AC921F,
            ID_VfInfo = 0x507B4B59, ID_VfGetControl = 0x23F1B133, ID_VfSetControl = 0x0733E009, ID_VfStatus = 0x21537AD4,
            ID_VoltStatus = 0x465F9BCF, ID_PerfDecrease = 0x7F7F4600, ID_ClkRanges = 0x64B43A6A,
            ID_GetPstates20 = 0x6FF81213, ID_SetPstates20 = 0x0F4DAE6B, ID_ThermalSensors = 0x65FE3AAD, ID_FullName = 0xCEEE8E9F, ID_RamType = 0x57F7CAAC;
        // Private thermal sensor list: version, mask, 8 reserved ints, 32 temperatures in 1/256 °C (absent = 255 °C).
        private const int ThermSize = 168, ThermVer = 0x000200A8, ThermTemps = 40, MemSlot = 9, Rtx50MemSlot = 2;
        private static int _thermBits = -1;

        private const int InfoSize = 6188, InfoVer = 0x0001182C, InfoStride = 24;
        private const int CtrlSize = 9248, CtrlVer = 0x00012420, CtrlStride = 36, CtrlOffsetField = 0x14;
        private const int StatSize = 7208, StatVer = 0x00011C28, StatStride = 28;
        private const int VoltSize = 76, VoltVer = 0x0001004C;
        private const int RangeSize = 2344, RangeVer = 0x00010928;
        private const int Points = 0x44, Slots = 255;
        // NV_GPU_PERF_PSTATES20_INFO_V2 (public nvapi.h): header 20 B, 16 pstates × 456 B (id, flags, 8 clocks × 44 B,
        // 4 base voltages × 24 B), then the over-volt block. Clock entry: domain, type, flags, delta {value, min, max} kHz,
        // then the clock itself. Checked on an RTX 5070 Ti laptop: P0 memory = domain 4, editable, delta range -1000..+3000.
        private const int PsSize = 0x1CF8, PsVer = 0x00021CF8, PsHead = 20, PsEntry = 456, PsClock = 44, MemDomain = 4;

        private static readonly object Gate = new object();
        private static IntPtr _gpu;
        private static bool _inited;
        private static int _initTick;
        public static string LastError = "";

        private static T Fn<T>(uint id) where T : class
        {
            IntPtr p = QueryInterface(id);
            if (p == IntPtr.Zero) throw new InvalidOperationException("NVAPI function 0x" + id.ToString("X8") + " missing");
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        public static bool Init()
        {
            lock (Gate)
            {
                if (_gpu != IntPtr.Zero) return true;
                // A failed start (dGPU asleep, driver resetting) is tried again, at most every 5 s, instead of for the rest
                // of the run: Re-read then works once the GPU is back (audit F-12).
                if (_inited && unchecked(Environment.TickCount - _initTick) < 5000) return false;
                _inited = true; _initTick = Environment.TickCount;
                try
                {
                    int r = Fn<D_Init>(ID_Initialize)();
                    if (r != 0) { LastError = "NvAPI_Initialize " + r; return false; }
                    IntPtr[] h = new IntPtr[64]; int n;
                    r = Fn<D_Enum>(ID_Enum)(h, out n);
                    if (r != 0 || n < 1) { LastError = "no NVIDIA GPU (" + r + ")"; return false; }
                    _gpu = h[0];
                    return true;
                }
                catch (Exception ex) { LastError = ex.Message; return false; }
            }
        }

        /// <summary>The driver's own number for the kind of video memory, -1 = no answer (tests print it).</summary>
        internal static int MemoryTypeNumber() { if (!Init()) return -1; lock (Gate) try { uint v; return Fn<D_UInt>(ID_RamType)(_gpu, out v) == 0 ? (int)v : -1; } catch { return -1; } }
        /// <summary>"GDDR6" and so on, null = the driver does not say or says something new.</summary>
        public static string MemoryType() { switch (MemoryTypeNumber()) { case 8: return "GDDR5"; case 10: return "GDDR5X"; case 14: return "GDDR6"; case 15: return "GDDR6X"; default: return null; } }

        private static IntPtr Alloc(int size, int ver)
        {
            IntPtr b = Marshal.AllocHGlobal(size);
            for (int i = 0; i < size; i += 4) Marshal.WriteInt32(b, i, 0);
            Marshal.WriteInt32(b, 0, ver);
            return b;
        }

        private static uint[] ReadMask(IntPtr info)
        {
            uint[] m = new uint[8];
            for (int i = 0; i < 8; i++) m[i] = (uint)Marshal.ReadInt32(info, 4 + i * 4);
            return m;
        }

        private static void WriteMask(IntPtr buf, uint[] m) { for (int i = 0; i < 8; i++) Marshal.WriteInt32(buf, 4 + i * 4, (int)m[i]); }
        private static bool Bit(uint[] m, int i) { return (m[i >> 5] & (1u << (i & 31))) != 0; }

        /// <summary>Reads the editable core points (type 0 + voltage based), low to high voltage. Null on failure (see LastError).</summary>
        public static List<CurvePoint> Read()
        {
            if (!Init()) return null;
            lock (Gate)
            {
                IntPtr info = Alloc(InfoSize, InfoVer), stat = Alloc(StatSize, StatVer), ctrl = Alloc(CtrlSize, CtrlVer);
                try
                {
                    int r = Fn<D_Buf>(ID_VfInfo)(_gpu, info);
                    if (r != 0) { LastError = "VF info " + r; return null; }
                    uint[] mask = ReadMask(info);
                    bool any = false; foreach (uint x in mask) if (x != 0) any = true;
                    if (!any) { LastError = "VF info: empty mask (curve not exposed on this GPU)"; return null; }

                    WriteMask(stat, mask);
                    r = Fn<D_Buf>(ID_VfStatus)(_gpu, stat);
                    if (r != 0) { LastError = "VF status " + r; return null; }
                    WriteMask(ctrl, mask);
                    r = Fn<D_Buf>(ID_VfGetControl)(_gpu, ctrl);
                    if (r != 0) { LastError = "VF control " + r; return null; }

                    var list = new List<CurvePoint>();
                    for (int i = 0; i < Slots; i++)
                    {
                        if (!Bit(mask, i)) continue;
                        int ib = Points + i * InfoStride;
                        if (Marshal.ReadInt32(info, ib) != 0 || Marshal.ReadByte(info, ib + 4) != 1) continue;   // not an editable core point
                        int sb = Points + i * StatStride;
                        if (Marshal.ReadInt32(stat, sb) != 0) continue;                                         // memory domain
                        int fk = Marshal.ReadInt32(stat, sb + 4), uv = Marshal.ReadInt32(stat, sb + 8);
                        int off = Marshal.ReadInt32(ctrl, Points + i * CtrlStride + CtrlOffsetField);
                        list.Add(new CurvePoint { Slot = i, FreqMhz = fk / 1000, VoltageMv = uv / 1000, OffsetMhz = off / 1000 });
                    }
                    list.Sort(delegate(CurvePoint a, CurvePoint b) { return a.VoltageMv != b.VoltageMv ? a.VoltageMv.CompareTo(b.VoltageMv) : a.Slot.CompareTo(b.Slot); });
                    LastError = "";
                    return list;
                }
                catch (Exception ex) { LastError = ex.Message; return null; }
                finally { Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(stat); Marshal.FreeHGlobal(ctrl); }
            }
        }

        /// <summary>
        /// Sets per-slot offsets (MHz) by read-modify-write of the whole control table; slots not in the map keep their
        /// offset. Needs admin. Returns false + LastError on failure. resetAll = zero every editable slot first.
        /// </summary>
        public static bool WriteOffsets(Dictionary<int, int> offsetMhzBySlot, bool resetAll)
        {
            if (!Init()) return false;
            lock (Gate)
            {
                IntPtr info = Alloc(InfoSize, InfoVer), stat = Alloc(StatSize, StatVer), ctrl = Alloc(CtrlSize, CtrlVer);
                try
                {
                    int r = Fn<D_Buf>(ID_VfInfo)(_gpu, info);
                    if (r != 0) { LastError = "VF info " + r; return false; }
                    uint[] mask = ReadMask(info);
                    // Same filter as Read: memory-domain points can pass the info check, and the lab never touches
                    // memory (audit N-07). Without the status table we can't tell them apart: write nothing.
                    WriteMask(stat, mask);
                    r = Fn<D_Buf>(ID_VfStatus)(_gpu, stat);
                    if (r != 0) { LastError = "VF status " + r; return false; }
                    WriteMask(ctrl, mask);
                    r = Fn<D_Buf>(ID_VfGetControl)(_gpu, ctrl);
                    if (r != 0) { LastError = "VF control " + r; return false; }
                    for (int i = 0; i < Slots; i++)
                    {
                        if (!Bit(mask, i)) continue;
                        int ib = Points + i * InfoStride;
                        if (Marshal.ReadInt32(info, ib) != 0 || Marshal.ReadByte(info, ib + 4) != 1) continue;
                        if (Marshal.ReadInt32(stat, Points + i * StatStride) != 0) continue;   // memory domain
                        int at = Points + i * CtrlStride + CtrlOffsetField;
                        int mhz;
                        if (offsetMhzBySlot != null && offsetMhzBySlot.TryGetValue(i, out mhz)) Marshal.WriteInt32(ctrl, at, mhz * 1000);
                        else if (resetAll) Marshal.WriteInt32(ctrl, at, 0);
                    }
                    Marshal.WriteInt32(ctrl, 0, CtrlVer);
                    WriteMask(ctrl, mask);
                    r = Fn<D_Buf>(ID_VfSetControl)(_gpu, ctrl);
                    if (r != 0) { LastError = r == -137 ? "needs Administrator" : "VF set " + r; return false; }
                    return true;
                }
                catch (Exception ex) { LastError = ex.Message; return false; }
                finally { Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(stat); Marshal.FreeHGlobal(ctrl); }
            }
        }

        /// <summary>Stock curve, and no clock cap (a lab curve whose top needed one sets it again after this).</summary>
        public static bool ResetToStock() { Nvml.UnlockClocks(); return WriteOffsets(null, true); }

        /// <summary>Live core voltage in mV, 0 if unknown.</summary>
        public static int VoltageMv()
        {
            if (!Init()) return 0;
            lock (Gate)
            {
                IntPtr b = Alloc(VoltSize, VoltVer);
                try { return Fn<D_Buf>(ID_VoltStatus)(_gpu, b) == 0 ? Marshal.ReadInt32(b, 0x28) / 1000 : 0; }
                catch { return 0; }
                finally { Marshal.FreeHGlobal(b); }
            }
        }

        /// <summary>
        /// Memory (junction) temperature in °C, 0 = not reported, from the private thermal sensor list (1/256 °C, 255 = absent).
        /// Which slot holds the memory depends on the generation: GDDR6X cards (RTX 30 / 40) use slot 9; on the RTX 50 series
        /// slot 9 is empty and slot 2 is the memory junction: checked on an RTX 5070 Ti laptop, where it matched HWiNFO's
        /// "GPU Memory Junction Temperature" to the degree (52 °C idle, 56 °C after a load). Slot 1 there is the GPU
        /// temperature. NVML and the public NvAPI thermal call expose only the GPU temperature; HWiNFO's hot spot and per-chip
        /// memory temperatures come from elsewhere (its own driver), not from this list.
        /// </summary>
        private static int _rtx50 = -1;
        /// <summary>An RTX 50 series GPU (Blackwell), from the driver's GPU name.</summary>
        private static bool Rtx50()
        {
            if (_rtx50 < 0)
            {
                var name = new StringBuilder(64);
                // Only an answer is remembered: a name call that failed once (GPU asleep, driver restarting) used to
                // mean "not an RTX 50" until the lab was restarted (audit FB-06).
                try { if (Fn<D_Name>(ID_FullName)(_gpu, name) == 0) _rtx50 = Regex.IsMatch(name.ToString(), @"\bRTX\s*50[5-9]0\b") ? 1 : 0; }
                catch { _rtx50 = 0; }
            }
            return _rtx50 == 1;
        }

        // A first look that found no sensor at all is tried again (every 5 s, 5 times) before "this GPU reports none"
        // is final: at start-up the GPU can be asleep or the driver restarting, and that one miss switched the memory
        // temperature off for the whole run, and with it the memory scan's heat pause (audit FB-06).
        private static int _thermMisses; private static DateTime _thermNext = DateTime.MinValue;
        private static void ThermMiss() { if (++_thermMisses >= 5) _thermBits = 0; else _thermNext = Mono.Now.AddSeconds(5); }

        public static int MemoryTempC()
        {
            if (_thermBits == 0 || !Init()) return 0;
            if (_thermBits < 0 && Mono.Now < _thermNext) return 0;
            lock (Gate)
            {
                IntPtr b = Alloc(ThermSize, ThermVer);
                try
                {
                    D_Buf f = Fn<D_Buf>(ID_ThermalSensors);
                    if (_thermBits < 0)
                    {
                        // how many sensors this GPU has: the call fails for a mask bit past the last one
                        int n = 0;
                        for (; n < 32; n++)
                        {
                            for (int i = 0; i < ThermSize; i += 4) Marshal.WriteInt32(b, i, 0);
                            Marshal.WriteInt32(b, 0, ThermVer); Marshal.WriteInt32(b, 4, 1 << n);
                            if (f(_gpu, b) != 0) break;
                        }
                        if (n == 0) { ThermMiss(); return 0; }   // nothing answered: maybe only for now
                        _thermBits = n;
                        if (n <= Rtx50MemSlot) { _thermBits = 0; return 0; }   // no memory slot: stop asking
                        for (int i = 0; i < ThermSize; i += 4) Marshal.WriteInt32(b, i, 0);
                        Marshal.WriteInt32(b, 0, ThermVer);
                    }
                    Marshal.WriteInt32(b, 4, (int)((1L << _thermBits) - 1));
                    if (f(_gpu, b) != 0) return 0;
                    Func<int, int> at = slot =>
                    {
                        if (slot >= _thermBits) return 0;
                        int c = (int)Math.Round(Marshal.ReadInt32(b, ThermTemps + 4 * slot) / 256.0);
                        return c > 0 && c < 150 ? c : 0;
                    };
                    int mem = at(MemSlot);
                    if (mem == 0 && Rtx50()) mem = at(Rtx50MemSlot);
                    return mem;
                }
                catch { if (_thermBits < 0) ThermMiss(); else _thermBits = 0; return 0; }   // function missing on this driver: stop asking
                finally { Marshal.FreeHGlobal(b); }
            }
        }

        /// <summary>Public NVAPI perf decrease flags (nvapi.h NV_GPU_PERF_DECREASE_*); -1 if the call failed.</summary>
        public static long PerfDecrease()
        {
            if (!Init()) return -1;
            lock (Gate)
            {
                try { uint f; return Fn<D_UInt>(ID_PerfDecrease)(_gpu, out f) == 0 ? (long)f : -1; }
                catch { return -1; }
            }
        }

        public static string PerfDecreaseText(long f)
        {
            if (f < 0) return "n/a";
            if (f == 0) return "none";
            var p = new List<string>();
            if ((f & 0x1) != 0) p.Add("thermal");
            if ((f & 0x2) != 0) p.Add("power control");
            if ((f & 0x4) != 0) p.Add("AC/battery");
            if ((f & 0x8) != 0) p.Add("API");
            if ((f & 0x10) != 0) p.Add("insufficient power");
            long known = 0x1F;
            if ((f & ~known) != 0) p.Add("other 0x" + (f & ~known).ToString("X"));
            return string.Join(", ", p.ToArray());
        }

        /// <summary>Allowed core offset range in MHz (min, max); (0,0) if unknown.</summary>
        /// <summary>
        /// The memory clock offset at full speed (P0), in the driver's MHz (the unit NVML and the Memory tile show), with
        /// the range the driver allows and the P0 memory clock it applies to. False = can't be read or not editable here
        /// (then the GPU has no memory overclocking: many laptops lock it).
        /// </summary>
        private static int _memType = 1;   // P0 memory clock entry's type as the driver reports it (MemOffset sets it)

        public static bool MemOffset(out int offsetMhz, out int minMhz, out int maxMhz, out int baseMhz)
        {
            offsetMhz = minMhz = maxMhz = baseMhz = 0;
            if (!Init()) return false;
            lock (Gate)
            {
                IntPtr b = Alloc(PsSize, PsVer);
                try
                {
                    int r = Fn<D_Buf>(ID_GetPstates20)(_gpu, b);
                    if (r != 0) { LastError = "pstates " + r; return false; }
                    int np = Math.Min(16, Marshal.ReadInt32(b, 8)), nc = Math.Min(8, Marshal.ReadInt32(b, 12));
                    for (int p = 0; p < np; p++)
                    {
                        int pb = PsHead + p * PsEntry;
                        if (Marshal.ReadInt32(b, pb) != 0) continue;   // P0 only
                        for (int c = 0; c < nc; c++)
                        {
                            int cb = pb + 8 + c * PsClock;
                            if (Marshal.ReadInt32(b, cb) != MemDomain) continue;
                            offsetMhz = Marshal.ReadInt32(b, cb + 12) / 1000;
                            minMhz = Marshal.ReadInt32(b, cb + 16) / 1000; maxMhz = Marshal.ReadInt32(b, cb + 20) / 1000;
                            // The clock after the delta: SINGLE (type 0) holds one frequency, RANGE (type 1) a min and a max
                            // (the 5070 Ti laptop reports its memory as RANGE with min = max). The write repeats the type.
                            _memType = Marshal.ReadInt32(b, cb + 4);
                            int maxK = _memType == 1 ? Marshal.ReadInt32(b, cb + 28) : 0;
                            baseMhz = (maxK > 0 ? maxK : Marshal.ReadInt32(b, cb + 24)) / 1000;
                            bool editable = (Marshal.ReadInt32(b, 4) & 1) != 0 && (Marshal.ReadInt32(b, pb + 4) & 1) != 0 && (Marshal.ReadInt32(b, cb + 8) & 1) != 0;
                            if (!editable) { LastError = "memory clock is locked on this GPU"; return false; }
                            if (maxMhz <= 0) { LastError = "memory clock cannot be raised on this GPU"; return false; }   // audit F-18
                            return true;
                        }
                    }
                    LastError = "no P0 memory clock"; return false;
                }
                catch (Exception ex) { LastError = ex.Message; return false; }
                finally { Marshal.FreeHGlobal(b); }
            }
        }

        /// <summary>
        /// Sets the P0 memory clock offset (MHz, 0 = stock) and reads it back. Needs admin; lost on reboot / driver reset.
        /// TRAP (seen on an RTX 5070 Ti laptop, driver 2026-12): every pstates write clears the core V/F curve offsets, even a
        /// write that changes nothing. So the curve is read first and written back right after, then checked.
        /// </summary>
        public static bool SetMemOffset(int mhz)
        {
            if (!Init()) return false;
            int cur, min, max, bas;
            if (!MemOffset(out cur, out min, out max, out bas)) return false;
            List<CurvePoint> keep = Read();
            if (keep == null) return false;   // can't promise to keep the curve: don't touch anything
            if (mhz < min || mhz > max) { LastError = string.Format("memory offset {0:+0;-0} MHz is outside what the driver allows ({1:+0;-0}..{2:+0;-0})", mhz, min, max); return false; }
            lock (Gate)
            {
                IntPtr b = Alloc(PsSize, PsVer);
                try
                {
                    // Only P0's memory entry: the core offset and every other pstate stay as they are.
                    Marshal.WriteInt32(b, 8, 1); Marshal.WriteInt32(b, 12, 1); Marshal.WriteInt32(b, 16, 0);
                    int cb = PsHead + 8;
                    Marshal.WriteInt32(b, cb, MemDomain); Marshal.WriteInt32(b, cb + 4, _memType);   // the type the driver reported (read just above)
                    Marshal.WriteInt32(b, cb + 12, mhz * 1000);
                    int r = Fn<D_Buf>(ID_SetPstates20)(_gpu, b);
                    if (r != 0) { LastError = "set memory offset " + r + (r == -137 ? " (run as Administrator)" : r == -5 ? " (the driver refused the values)" : ""); return false; }
                }
                catch (Exception ex) { LastError = ex.Message; return false; }
                finally { Marshal.FreeHGlobal(b); }
            }
            string memErr = null;
            if (!MemOffset(out cur, out min, out max, out bas)) memErr = LastError;
            else if (cur != mhz) memErr = string.Format("the driver did not take the memory offset (asked {0:+0;-0}, it shows {1:+0;-0} MHz)", mhz, cur);
            if (!KeepCurve(keep)) return false;
            if (memErr != null) { LastError = memErr; return false; }
            LastError = ""; return true;
        }

        /// <summary>Puts the core curve offsets back as they were before a pstates write. False = the curve could not be restored.</summary>
        private static bool KeepCurve(List<CurvePoint> keep)
        {
            if (!keep.Any(p => p.OffsetMhz != 0)) return true;
            Func<bool> same = () =>
            {
                List<CurvePoint> now = Read();
                if (now == null) return false;
                var by = now.ToDictionary(p => p.Slot, p => p.OffsetMhz);
                return keep.All(p => { int o; return by.TryGetValue(p.Slot, out o) && Math.Abs(o - p.OffsetMhz) <= 1; });
            };
            if (same()) return true;
            var offsets = keep.ToDictionary(p => p.Slot, p => p.OffsetMhz);
            if (WriteOffsets(offsets, true) && same()) return true;
            string why = LastError.Length > 0 ? ": " + LastError : " (read-back mismatch)";
            // A write that half took leaves a curve nobody tested: stock is the safe state, and what the message says
            // (audit F-03).
            bool stock = ResetToStock();
            LastError = "the memory clock was changed, but the GPU curve could not be put back (" + (stock ? "it is stock now" : "and could not be set to stock either: press Reset to stock") + ")" + why;
            return false;
        }

        public static void CoreRange(out int minMhz, out int maxMhz)
        {
            minMhz = maxMhz = 0;
            if (!Init()) return;
            lock (Gate)
            {
                IntPtr b = Alloc(RangeSize, RangeVer);
                try
                {
                    if (Fn<D_Buf>(ID_ClkRanges)(_gpu, b) != 0) return;
                    int n = Math.Min(32, Marshal.ReadInt32(b, 4));
                    for (int i = 0; i < n; i++)
                    {
                        int e = 0x28 + i * 72;
                        if (Marshal.ReadInt32(b, e + 4) != 0) continue;
                        maxMhz = Marshal.ReadInt32(b, e + 40) / 1000;
                        minMhz = Marshal.ReadInt32(b, e + 44) / 1000;
                        return;
                    }
                }
                catch { }
                finally { Marshal.FreeHGlobal(b); }
            }
        }
    }
}
