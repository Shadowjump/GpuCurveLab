using System;
using System.Runtime.InteropServices;

namespace GpuLab
{
    /// <summary>Public NVML sensors (nvml.dll in System32). Polling keeps the dGPU awake: only poll while the window is open.</summary>
    /// <summary>The coolest GPU temperature read in the last few hours (every Nvml.Read feeds it: the window's 500 ms
    /// tick, the scans). The cold check cools to just above it: today's idle, whatever the season or the room, where
    /// the profile's idle was one reading from the day it was recorded. Kept in 15-minute buckets, so a cold morning
    /// stops counting by the afternoon.</summary>
    internal static class CoolTrack
    {
        public const int BucketMinutes = 15, Buckets = 12;   // 3 hours: covers the idle before a long scan
        private static readonly object Gate = new object();
        private static readonly int[] Min = new int[Buckets];
        private static readonly long[] Slot = new long[Buckets];

        public static void Note(int c, DateTime now)
        {
            if (c <= 0 || c > 110) return;   // 0 = no reading (laptop GPU asleep)
            long k = now.Ticks / TimeSpan.FromMinutes(BucketMinutes).Ticks; int i = (int)(k % Buckets);
            lock (Gate) { if (Slot[i] != k) { Slot[i] = k; Min[i] = c; } else if (c < Min[i]) Min[i] = c; }
        }

        /// <summary>0 = nothing read in the window.</summary>
        public static int Coolest(DateTime now)
        {
            long k = now.Ticks / TimeSpan.FromMinutes(BucketMinutes).Ticks; int best = 0;
            lock (Gate) for (int i = 0; i < Buckets; i++) if (Slot[i] > k - Buckets && Slot[i] <= k && Min[i] > 0 && (best == 0 || Min[i] < best)) best = Min[i];
            return best;
        }

        /// <summary>The cold check's cool-down goal: the coolest temperature read in the last 3 hours (CoolTrack, = today's
        /// idle) + AboveSeenC, or the profile's idle + AboveIdleC if that is cooler. Was profile idle + 8: on a
        /// 5070 Ti laptop (profile idle 46 °C, real idle ~40) that was 54 °C, reached ~10 s after full load, and at 54 °C
        /// the boost already sat 1-3 bins under the clock, so no check could reach it ("not reached"). Measured cooling
        /// after 90 s at 139 W: 54 °C at 10 s, 48 at 45 s, 47 at 65 s, 45 at 100 s, 43 at 175 s; the one pass so far
        /// started at 47 °C. A goal the GPU can't reach today (hot room) costs time, not results: the wait ends when the
        /// temperature hasn't dropped for 45 s, at most ScanEngine.ColdMaxWaitSeconds.</summary>
        public const int AboveSeenC = 2, AboveIdleC = 1, NoProfileC = 50;
        public static int Goal(int idleC, int seenC, int resumeC)
        {
            int g = 0;
            if (idleC > 0) g = idleC + AboveIdleC;
            if (seenC > 0 && (g == 0 || seenC + AboveSeenC < g)) g = seenC + AboveSeenC;
            return g > 0 ? Math.Max(40, Math.Min(resumeC, g)) : Math.Min(resumeC, NoProfileC);
        }

        /// <summary>How cool the GPU must get before a step that ran at the wrong voltage is repeated: clearly cooler than it
        /// was in that step. The "too hot" resume point (throttle point - 19 °C or so) is no goal here: a well-cooled GPU is
        /// under it all the time, and the pause then cooled nothing (issue 4: full load 75 °C, resume 78 °C).</summary>
        public static int JumpGoal(int resumeAtC, int stepMaxC) { return stepMaxC > 0 ? Math.Min(resumeAtC, Math.Max(40, stepMaxC - 15)) : resumeAtC; }

        public static void Clear() { lock (Gate) { Array.Clear(Min, 0, Buckets); Array.Clear(Slot, 0, Buckets); } }
    }

    internal sealed class Nvml : IDisposable
    {
        [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] private static extern int nvmlShutdown();
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr dev);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetName(IntPtr dev, byte[] name, uint len);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetClockInfo(IntPtr dev, int type, out uint mhz);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetMaxClockInfo(IntPtr dev, int type, out uint mhz);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr dev, int sensor, out uint c);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mw);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr dev, out uint mw);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out Util u);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr dev, out ulong r);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPerformanceState(IntPtr dev, out int p);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementLimit(IntPtr dev, out uint mw);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr dev, out uint mw);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr dev, out uint minMw, out uint maxMw);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceSetPowerManagementLimit(IntPtr dev, uint mw);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetCount_v2(out uint n);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUUID(IntPtr dev, byte[] uuid, uint len);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperatureThreshold(IntPtr dev, int type, out uint c);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceSetGpuLockedClocks(IntPtr dev, uint minMhz, uint maxMhz);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceResetGpuLockedClocks(IntPtr dev);

        /// <summary>
        /// Caps the GPU clock at 'maxMhz' (like nvidia-smi -lgc 0,max). Needed when a flat curve's top can't be pulled
        /// down far enough (the driver's offsets stop at -1000 MHz): the top points then stay above the flat clock, and
        /// only this cap keeps the GPU from climbing to them. Lasts until UnlockClocks, a driver reset or a reboot.
        /// </summary>
        public static bool LockMaxClock(int maxMhz, out string error) { return LockClocks(0, maxMhz, out error); }

        /// <summary>
        /// Holds the GPU clock between min and max (like nvidia-smi -lgc min,max). min = max = f pins the clock: the
        /// driver then runs f at once, even under a light load, instead of idling in a low P-state for ~20 s.
        /// </summary>
        public static bool LockClocks(int minMhz, int maxMhz, out string error)
        {
            error = null;
            try
            {
                int r = nvmlInit_v2();
                if (r != 0) { error = "NVML init failed (" + r + ")"; return false; }
                try
                {
                    IntPtr d;
                    r = nvmlDeviceGetHandleByIndex_v2(0, out d);
                    if (r == 0) r = nvmlDeviceSetGpuLockedClocks(d, (uint)Math.Max(0, minMhz), (uint)Math.Max(1, maxMhz));
                    if (r == 0) _lockSet = true;
                    if (r != 0) error = r == 3 ? "the driver doesn't allow a GPU clock cap on this card" : r == 4 ? "no permission for a GPU clock cap (run as Administrator)" : "GPU clock cap failed (NVML " + r + ")";
                    return r == 0;
                }
                finally { nvmlShutdown(); }
            }
            catch (DllNotFoundException) { error = "NVML not found"; return false; }
            catch (EntryPointNotFoundException) { error = "this driver has no GPU clock cap"; return false; }
        }

        private static volatile bool _lockSet;
        /// <summary>This process set a clock cap or pin and has not managed to remove it since. Asked only where the user
        /// can be told (end of a scan, Reset to stock): cards that refuse clock locks never set one, so they never
        /// report this (audit FB-11).</summary>
        public static bool LockLeft { get { return _lockSet; } }

        /// <summary>Removes the clock cap (harmless when none is set).</summary>
        public static void UnlockClocks()
        {
            try
            {
                if (nvmlInit_v2() != 0) return;
                try { IntPtr d; if (nvmlDeviceGetHandleByIndex_v2(0, out d) == 0 && nvmlDeviceResetGpuLockedClocks(d) == 0) _lockSet = false; }
                finally { nvmlShutdown(); }
            }
            catch { }
        }

        [DllImport("nvml.dll")] private static extern int nvmlDeviceSetMemoryLockedClocks(IntPtr dev, uint minMhz, uint maxMhz);
        [DllImport("nvml.dll")] private static extern int nvmlDeviceResetMemoryLockedClocks(IntPtr dev);

        /// <summary>
        /// Pins the memory clock (like nvidia-smi -lmc f,f). The memory scan needs it: under steady compute work a GeForce
        /// driver drops to P2 after a few seconds, where the memory runs slower and a memory offset does not apply (RTX 5070
        /// Ti laptop: P0 14001, P2 11001 MHz). Pinned at P0's clock + offset, with the core clock held high too (LockClocks),
        /// it stays in P0. Lasts until UnlockMemClock, a driver reset or a reboot.
        /// </summary>
        public static bool LockMemClock(int mhz, out string error)
        {
            error = null;
            try
            {
                int r = nvmlInit_v2();
                if (r != 0) { error = "NVML init failed (" + r + ")"; return false; }
                try
                {
                    IntPtr d;
                    r = nvmlDeviceGetHandleByIndex_v2(0, out d);
                    if (r == 0) r = nvmlDeviceSetMemoryLockedClocks(d, (uint)mhz, (uint)mhz);
                    if (r != 0) error = r == 3 ? "the driver doesn't allow pinning the memory clock on this card" : r == 4 ? "no permission to pin the memory clock (run as Administrator)" : "memory clock pin failed (NVML " + r + ")";
                    return r == 0;
                }
                finally { nvmlShutdown(); }
            }
            catch (DllNotFoundException) { error = "NVML not found"; return false; }
            catch (EntryPointNotFoundException) { error = "this driver can't pin the memory clock"; return false; }
        }

        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetSupportedMemoryClocks(IntPtr dev, ref uint count, [Out] uint[] clocksMhz);

        /// <summary>The lowest memory clock the driver lists (its idle clock), 0 = unknown. For the memory scan's clock
        /// switches.</summary>
        public int LowestMemClock()
        {
            if (!Ok) return 0;
            try
            {
                uint n = 64; var c = new uint[64];
                if (nvmlDeviceGetSupportedMemoryClocks(_dev, ref n, c) != 0 || n == 0 || n > 64) return 0;
                uint low = 0;
                for (int i = 0; i < n; i++) if (c[i] > 0 && (low == 0 || c[i] < low)) low = c[i];
                return (int)low;
            }
            catch (EntryPointNotFoundException) { return 0; }
        }

        /// <summary>Removes the memory clock pin (harmless when none is set).</summary>
        public static void UnlockMemClock()
        {
            try
            {
                if (nvmlInit_v2() != 0) return;
                try { IntPtr d; if (nvmlDeviceGetHandleByIndex_v2(0, out d) == 0) nvmlDeviceResetMemoryLockedClocks(d); }
                finally { nvmlShutdown(); }
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)] private struct Util { public uint Gpu, Mem; }

        private IntPtr _dev;
        public bool Ok { get; private set; }
        public string Name { get; private set; }
        /// <summary>NVIDIA GPUs in this PC. The lab drives exactly one (NVAPI, NVML and CUDA each take "the first"): with more it refuses.</summary>
        public int Count { get; private set; }
        /// <summary>Name + the card's own UUID: what the stored profile / scan / curve are tied to. "" = unknown.</summary>
        public string Identity { get; private set; }

        public Nvml()
        {
            bool inited = false;
            try
            {
                if (nvmlInit_v2() != 0) return;
                inited = true;
                Identity = "";
                uint n; Count = nvmlDeviceGetCount_v2(out n) == 0 ? (int)n : 1;
                if (nvmlDeviceGetHandleByIndex_v2(0, out _dev) != 0) { try { nvmlShutdown(); } catch { } return; }   // init succeeded: undo it (N-12)
                byte[] b = new byte[96];
                if (nvmlDeviceGetName(_dev, b, (uint)b.Length) == 0) Name = System.Text.Encoding.ASCII.GetString(b).TrimEnd('\0');
                byte[] u = new byte[96];
                try { if (nvmlDeviceGetUUID(_dev, u, (uint)u.Length) == 0) Identity = ((Name ?? "") + " " + System.Text.Encoding.ASCII.GetString(u).TrimEnd('\0')).Trim(); }
                catch (EntryPointNotFoundException) { }
                Ok = true;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { if (inited && !Ok) try { nvmlShutdown(); } catch { } }   // init took: undo it (audit F-19)
        }

        /// <summary>A clock from the driver, 0 = no reading. Seen on an RTX 5070 Ti laptop at rest: the call succeeds but
        /// says 65535 MHz (0xFFFF). Taken as a clock it would count as "reached" in a scan's warm-up and cold check.</summary>
        internal static int Clock(uint mhz) { return mhz >= 0xFFFF ? 0 : (int)mhz; }

        public Sample Read()
        {
            Sample s = new Sample { Time = Mono.Now };   // only ever used for elapsed time (Profile.Summarize's settled tail)
            if (!Ok) return s;
            uint v; int p; Util u; ulong r;
            if (nvmlDeviceGetClockInfo(_dev, 0, out v) == 0) s.CoreMhz = Clock(v);
            if (nvmlDeviceGetClockInfo(_dev, 2, out v) == 0) s.MemMhz = Clock(v);
            if (nvmlDeviceGetTemperature(_dev, 0, out v) == 0) { s.TempC = (int)v; CoolTrack.Note(s.TempC, Mono.Now); }
            if (nvmlDeviceGetPowerUsage(_dev, out v) == 0) s.PowerW = v / 1000.0;
            if (nvmlDeviceGetEnforcedPowerLimit(_dev, out v) == 0) s.PowerLimitW = v / 1000.0;
            if (nvmlDeviceGetUtilizationRates(_dev, out u) == 0) s.LoadPct = (int)u.Gpu;
            if (nvmlDeviceGetCurrentClocksThrottleReasons(_dev, out r) == 0) s.Reasons = r;
            if (nvmlDeviceGetPerformanceState(_dev, out p) == 0) s.PState = p;
            return s;
        }

        /// <summary>
        /// The temperature at which a test is paused to cool down: 4 °C under where THIS GPU starts to throttle
        /// (NVML thresholds: 3 = "GPU max", the normal operating limit; 1 = slowdown). The driver starts pulling the
        /// clock down a couple of degrees before that limit, and a throttling GPU muddies a result.
        /// Unknown thresholds: a conservative 80.
        /// </summary>
        public int PauseAtC()
        {
            int limit = 0;
            foreach (int type in new[] { 3, 1 })
            {
                int c = Threshold(type);
                if (c >= 60 && c <= 120 && (limit == 0 || c < limit)) limit = c;
            }
            return limit > 0 ? limit - 4 : 80;
        }

        /// <summary>NVML temperature threshold in °C (0 shutdown, 1 slowdown, 2 memory max, 3 GPU max); 0 = not reported.</summary>
        public int Threshold(int type)
        {
            if (!Ok) return 0;
            uint c;
            try { return nvmlDeviceGetTemperatureThreshold(_dev, type, out c) == 0 ? (int)c : 0; }
            catch (EntryPointNotFoundException) { return 0; }
        }

        /// <summary>
        /// The card's power limit in mW: what is set now, its default and the range its maker allows. True only when
        /// the limit can really be changed here: the driver reports a current limit AND a range around the default.
        /// Many laptop GPUs report a range but no settable limit (the laptop's firmware owns it): those return false.
        /// </summary>
        public bool PowerLimit(out int nowMw, out int defaultMw, out int minMw, out int maxMw)
        {
            nowMw = defaultMw = minMw = maxMw = 0;
            if (!Ok) return false;
            try
            {
                uint now, def, min, max;
                if (nvmlDeviceGetPowerManagementLimit(_dev, out now) != 0) return false;
                if (nvmlDeviceGetPowerManagementDefaultLimit(_dev, out def) != 0 || def == 0) return false;
                if (nvmlDeviceGetPowerManagementLimitConstraints(_dev, out min, out max) != 0) return false;
                nowMw = (int)now; defaultMw = (int)def; minMw = (int)min; maxMw = (int)max;
                return min > 0 && max > min && def >= min && def <= max;
            }
            catch (EntryPointNotFoundException) { return false; }
        }

        /// <summary>What the report shows even when the limit is not settable (0 = not reported).</summary>
        public void PowerLimitRaw(out int nowMw, out int defaultMw, out int minMw, out int maxMw)
        {
            nowMw = defaultMw = minMw = maxMw = 0;
            if (!Ok) return;
            try
            {
                uint v, a, b;
                if (nvmlDeviceGetPowerManagementLimit(_dev, out v) == 0) nowMw = (int)v;
                if (nvmlDeviceGetPowerManagementDefaultLimit(_dev, out v) == 0) defaultMw = (int)v;
                if (nvmlDeviceGetPowerManagementLimitConstraints(_dev, out a, out b) == 0) { minMw = (int)a; maxMw = (int)b; }
            }
            catch (EntryPointNotFoundException) { }
        }

        /// <summary>Sets the power limit (mW, inside the card's own range; needs Administrator) and reads it back.</summary>
        public bool SetPowerLimit(int mw, out string error)
        {
            error = null;
            int now, def, min, max;
            if (!PowerLimit(out now, out def, out min, out max)) { error = "this GPU's power limit can't be changed"; return false; }
            if (mw < min || mw > max) { error = string.Format("outside the range this card allows ({0}-{1} W)", min / 1000, max / 1000); return false; }
            int r = nvmlDeviceSetPowerManagementLimit(_dev, (uint)mw);
            if (r != 0) { error = r == 4 ? "needs Administrator" : r == 3 ? "not supported by this GPU / driver" : "NVML error " + r; return false; }
            uint back;
            if (nvmlDeviceGetPowerManagementLimit(_dev, out back) != 0 || Math.Abs((int)back - mw) > 1000)
            { error = "the driver did not take the value"; return false; }
            return true;
        }

        [DllImport("nvml.dll")] private static extern int nvmlSystemGetDriverVersion(byte[] version, uint len);
        [StructLayout(LayoutKind.Sequential)] private struct ClockOffset { public uint Version, Type, PState; public int NowMhz, MinMhz, MaxMhz; }
        [DllImport("nvml.dll")] private static extern int nvmlDeviceGetClockOffsets(IntPtr dev, ref ClockOffset o);

        public static string DriverVersion()
        {
            try
            {
                if (nvmlInit_v2() != 0) return "unknown";
                try { byte[] b = new byte[80]; return nvmlSystemGetDriverVersion(b, (uint)b.Length) == 0 ? System.Text.Encoding.ASCII.GetString(b).TrimEnd('\0') : "unknown"; }
                finally { nvmlShutdown(); }
            }
            catch (DllNotFoundException) { return "unknown"; }
            catch (EntryPointNotFoundException) { return "unknown"; }
        }

        /// <summary>For the GPU info report: NVML's own whole-curve offsets, the public way in on GPUs whose curve points
        /// can't be edited (issue 6). Reads only.</summary>
        public static void RawOffsets(Action<string> line)
        {
            try
            {
                int r = nvmlInit_v2();
                if (r != 0) { line("NVML offsets: init " + r); return; }
                try
                {
                    IntPtr d; r = nvmlDeviceGetHandleByIndex_v2(0, out d);
                    if (r != 0) { line("NVML offsets: no GPU (" + r + ")"); return; }
                    foreach (uint type in new uint[] { 0, 2 })
                    {
                        // The older nvmlDeviceGetGpcClkVfOffset answers "not supported" even on an RTX 5080 (driver 621.24).
                        var o = new ClockOffset { Version = 24 | (1u << 24), Type = type, PState = 0 };
                        r = nvmlDeviceGetClockOffsets(d, ref o);
                        line("NVML " + (type == 0 ? "core" : "memory") + " offset: answer " + r + (r == 0 ? ", now " + o.NowMhz + ", range " + o.MinMhz + " .. " + o.MaxMhz + " MHz" : r == 3 ? " (not supported)" : ""));
                    }
                }
                finally { nvmlShutdown(); }
            }
            catch (DllNotFoundException) { line("NVML offsets: NVML not found"); }
            catch (EntryPointNotFoundException) { line("NVML offsets: this driver has no such call"); }
        }

        public int MaxCoreMhz()
        {
            uint v;
            return Ok && nvmlDeviceGetMaxClockInfo(_dev, 0, out v) == 0 ? Clock(v) : 0;
        }

        public void Dispose() { if (Ok) { try { nvmlShutdown(); } catch { } Ok = false; } }

        /// <summary>Short text for what is holding the clock down.</summary>
        public static string ReasonText(ulong r)
        {
            if (r == 0) return "none";
            var parts = new System.Collections.Generic.List<string>();
            if ((r & 0x1) != 0) parts.Add("not fully busy");   // NVML "GPU idle": also set in games that leave gaps between frames (FPS cap, V-Sync, CPU), even at 98 % load
            if ((r & 0x4) != 0) parts.Add("power limit");
            if ((r & 0x8) != 0) parts.Add("HW slowdown");
            if ((r & 0x20) != 0) parts.Add("thermal (SW)");
            if ((r & 0x40) != 0) parts.Add("thermal (HW)");
            if ((r & 0x80) != 0) parts.Add("power brake");
            if ((r & 0x2) != 0) parts.Add("clock lock");
            if ((r & 0x100) != 0) parts.Add("display");
            ulong known = 0x1 | 0x2 | 0x4 | 0x8 | 0x20 | 0x40 | 0x80 | 0x100;
            if ((r & ~known) != 0) parts.Add("other 0x" + (r & ~known).ToString("X"));
            return string.Join(", ", parts.ToArray());
        }
    }

    internal sealed class Sample
    {
        public DateTime Time;
        public int CoreMhz, MemMhz, TempC, PState = -1;   // clocks: 0 = no reading (Nvml.Clock)
        public int LoadPct = -1;       // NVML utilisation; -1 = could not be read (never "0 % busy", audit N-04)
        public double PowerW, PowerLimitW;
        public int VoltageMv;          // from NvCurve (private NVAPI); 0 = unknown
        public ulong Reasons;
        public string Phase = "";
    }
}
