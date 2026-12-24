using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace GpuLab
{
    /// <summary>
    /// The GPU info report's look at what the driver itself answers, before the lab's own filter: tells a GPU whose curve
    /// is locked from one that lists it in a layout the lab doesn't know (issue 6, RTX 2000 Ada Laptop: every call
    /// succeeded, but no point passed as editable). Only "get" calls: writes nothing to the GPU.
    /// </summary>
    internal static partial class NvCurve
    {
        private static string Ints(IntPtr b, int at, int bytes)
        {
            return string.Join(" ", Enumerable.Range(0, bytes / 4).Select(i => Marshal.ReadInt32(b, at + i * 4).ToString()).ToArray());
        }

        /// <summary>"3-5,8" for 3, 4, 5, 8.</summary>
        private static string Ranges(List<int> n)
        {
            var parts = new List<string>();
            for (int i = 0; i < n.Count; )
            {
                int j = i; while (j + 1 < n.Count && n[j + 1] == n[j] + 1) j++;
                parts.Add(i == j ? n[i].ToString() : n[i] + "-" + n[j]);
                i = j + 1;
            }
            return string.Join(",", parts.ToArray());
        }

        /// <summary>Why the lab takes a listed point or not; the same checks, in the same order, as Read. "" = taken.</summary>
        private static string SkipReason(int infoType, int voltageBased, int statType)
        {
            if (infoType != 0) return "info type " + infoType + ", not 0";
            if (voltageBased != 1) return "voltage flag " + voltageBased + ", not 1";
            if (statType != 0) return "status type " + statType + ", not 0 (memory)";
            return "";
        }

        /// <summary>Each part on its own: one that fails or is missing on this driver must not hide the others.</summary>
        public static void RawReport(Action<string> line)
        {
            if (!Init()) { line("NVAPI did not start: " + LastError); return; }
            lock (Gate)
            {
                Action<string, Action> part = (name, a) => { try { a(); } catch (Exception ex) { line(name + ": EXCEPTION " + ex.Message); } };
                part("curve points", () => RawPoints(line));
                part("core offset ranges", () => RawRanges(line));
                part("pstates", () => RawPstates(line));
            }
        }

        private static void RawPoints(Action<string> line)
        {
            IntPtr info = Alloc(InfoSize, InfoVer), stat = Alloc(StatSize, StatVer), ctrl = Alloc(CtrlSize, CtrlVer);
            try
            {
                int ri = Fn<D_Buf>(ID_VfInfo)(_gpu, info);
                uint[] mask = ReadMask(info);
                WriteMask(stat, mask); WriteMask(ctrl, mask);
                int rs = Fn<D_Buf>(ID_VfStatus)(_gpu, stat), rc = Fn<D_Buf>(ID_VfGetControl)(_gpu, ctrl);
                line("curve points, driver answers (0 = ok): info " + ri + ", status " + rs + ", control " + rc);
                List<int> listed = Enumerable.Range(0, Slots).Where(i => Bit(mask, i)).ToList();
                line("points listed: " + listed.Count + (listed.Count > 0 ? " (slots " + Ranges(listed) + ")" : ""));
                Func<int, string> why = i =>
                {
                    int ib = Points + i * InfoStride;
                    return SkipReason(Marshal.ReadInt32(info, ib), Marshal.ReadByte(info, ib + 4), Marshal.ReadInt32(stat, Points + i * StatStride));
                };
                foreach (var g in listed.GroupBy(why).OrderBy(g => g.First()))
                    line("  " + (g.Key == "" ? "editable core points" : "skipped, " + g.Key) + ": " + g.Count() + " (slots " + Ranges(g.ToList()) + ")");
                line("header after the mask: info " + Ints(info, 36, Points - 36) + " | status " + Ints(stat, 36, Points - 36) + " | control " + Ints(ctrl, 36, Points - 36));
                if (listed.Any(i => why(i) == "")) return;   // the curve is in the report point by point already
                line("slot | info | status | control");
                foreach (int i in listed)
                    line(i + " | " + Ints(info, Points + i * InfoStride, InfoStride) + " | " + Ints(stat, Points + i * StatStride, StatStride) + " | " + Ints(ctrl, Points + i * CtrlStride, CtrlStride));
            }
            finally { Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(stat); Marshal.FreeHGlobal(ctrl); }
        }

        private static void RawRanges(Action<string> line)
        {
            IntPtr b = Alloc(RangeSize, RangeVer);
            try
            {
                int r = Fn<D_Buf>(ID_ClkRanges)(_gpu, b), n = r == 0 ? Math.Max(0, Math.Min(32, Marshal.ReadInt32(b, 4))) : 0;
                line("offset ranges: answer " + r + ", entries " + n);
                for (int i = 0; i < n; i++)
                {
                    int e = 0x28 + i * 72;
                    line("  clock " + Marshal.ReadInt32(b, e + 4) + ": " + Marshal.ReadInt32(b, e + 44) / 1000 + " .. " + Marshal.ReadInt32(b, e + 40) / 1000 + " MHz");
                }
            }
            finally { Marshal.FreeHGlobal(b); }
        }

        private static void RawPstates(Action<string> line)
        {
            IntPtr b = Alloc(PsSize, PsVer);
            try
            {
                int r = Fn<D_Buf>(ID_GetPstates20)(_gpu, b);
                line("pstates: answer " + r + (r == 0 ? ", editable " + (Marshal.ReadInt32(b, 4) & 1) : ""));
                if (r != 0) return;
                int np = Math.Max(0, Math.Min(16, Marshal.ReadInt32(b, 8))), nc = Math.Max(0, Math.Min(8, Marshal.ReadInt32(b, 12)));
                for (int p = 0; p < np; p++)
                {
                    int pb = PsHead + p * PsEntry;
                    for (int c = 0; c < nc; c++)
                    {
                        int cb = pb + 8 + c * PsClock;
                        line(string.Format("  P{0} (editable {1}) clock {2}: type {3}, editable {4}, offset {5} (range {6} .. {7}) kHz, data {8}",
                            Marshal.ReadInt32(b, pb), Marshal.ReadInt32(b, pb + 4) & 1, Marshal.ReadInt32(b, cb), Marshal.ReadInt32(b, cb + 4), Marshal.ReadInt32(b, cb + 8) & 1,
                            Marshal.ReadInt32(b, cb + 12), Marshal.ReadInt32(b, cb + 16), Marshal.ReadInt32(b, cb + 20), Ints(b, cb + 24, PsClock - 24)));
                    }
                }
            }
            finally { Marshal.FreeHGlobal(b); }
        }
    }
}
