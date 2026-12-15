using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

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

        private const uint ID_Initialize = 0x0150E828, ID_Enum = 0xE5AC921F,
            ID_VfInfo = 0x507B4B59, ID_VfGetControl = 0x23F1B133, ID_VfSetControl = 0x0733E009, ID_VfStatus = 0x21537AD4,
            ID_VoltStatus = 0x465F9BCF, ID_PerfDecrease = 0x7F7F4600, ID_ClkRanges = 0x64B43A6A;

        private const int InfoSize = 6188, InfoVer = 0x0001182C, InfoStride = 24;
        private const int CtrlSize = 9248, CtrlVer = 0x00012420, CtrlStride = 36, CtrlOffsetField = 0x14;
        private const int StatSize = 7208, StatVer = 0x00011C28, StatStride = 28;
        private const int VoltSize = 76, VoltVer = 0x0001004C;
        private const int RangeSize = 2344, RangeVer = 0x00010928;
        private const int Points = 0x44, Slots = 255;

        private static readonly object Gate = new object();
        private static IntPtr _gpu;
        private static bool _inited;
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
                if (_inited) return _gpu != IntPtr.Zero;
                _inited = true;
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
