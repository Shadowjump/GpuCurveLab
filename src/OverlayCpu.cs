using System;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace GpuLab
{
    // The CPU temperature for the game overlay (Windows has no counter for it), and CPU watts where Windows gives none.
    // MSI laptops: the laptop controller's own value, the one M-Helper shows (smoothed; the CPU's own sensor runs up to 10 °C
    // ahead of it for seconds). Every other PC: the CPU's own sensor through the PawnIO driver, when that is installed.
    // Everything here only reads.

    /// <summary>PawnIO with one of its signed modules (embedded, unmodified: see pawnio\).</summary>
    internal sealed class PawnIo : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint how, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);
        private const uint LoadBinary = (41394u << 16) | (0x821u << 2), ExecuteFn = (41394u << 16) | (0x841u << 2);

        private readonly SafeFileHandle _h;
        private PawnIo(SafeFileHandle h) { _h = h; }

        /// <summary>Is the driver there and answering?</summary>
        public static bool Installed()
        {
            using (SafeFileHandle h = CreateFileW(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) return !h.IsInvalid;
        }

        /// <summary>Null = the driver is missing or refuses the module (another kind of CPU); why = "" or the reason.</summary>
        public static PawnIo Open(string module, out string why)
        {
            why = "";
            SafeFileHandle h = CreateFileW(@"\\?\GLOBALROOT\Device\PawnIO", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                h.Dispose();
                why = "needs the free PawnIO driver.";
                return null;
            }
            byte[] code;
            using (Stream s = typeof(PawnIo).Assembly.GetManifestResourceStream("GpuLab.PawnIO." + module))
            {
                if (s == null) { h.Dispose(); why = module + " is missing in this build."; return null; }
                using (var m = new MemoryStream()) { s.CopyTo(m); code = m.ToArray(); }
            }
            int n;
            if (DeviceIoControl(h, LoadBinary, code, code.Length, null, 0, out n, IntPtr.Zero)) return new PawnIo(h);
            why = "PawnIO can't read this CPU (error " + Marshal.GetLastWin32Error() + ").";
            h.Dispose();
            return null;
        }

        public bool Read(string function, long address, out ulong value)
        {
            value = 0;
            var a = new byte[40]; var o = new byte[8]; int n;   // 32 bytes name, then the argument
            Encoding.ASCII.GetBytes(function, 0, function.Length, a, 0);
            BitConverter.GetBytes(address).CopyTo(a, 32);
            if (!DeviceIoControl(_h, ExecuteFn, a, a.Length, o, o.Length, out n, IntPtr.Zero)) return false;
            value = BitConverter.ToUInt64(o, 0);
            return true;
        }

        public void Dispose() { _h.Dispose(); }
    }

    /// <summary>Not thread-safe: the overlay's sampler calls it under its lock, on a background thread.</summary>
    internal sealed class OvlCpuSensor : IDisposable
    {
        private const double RetrySec = 10;
        private readonly bool _intel;
        private readonly double _tctlOffset;
        private ManagementObject _ec; private ManagementClass _ecPackage; private Mutex _ecLock, _pciLock;
        private PawnIo _pawn;
        private DateTime _ecNext, _pawnNext;
        private bool _ecWorks;   // it gave a value: never swap to the CPU's own sensor, the two differ
        private uint _energy; private long _energyAt;

        /// <summary>Why there is no temperature, for the settings window; "" = there is one, or not known yet.</summary>
        public volatile string Problem = "";
        /// <summary>"controller", "CPU sensor" or "": where the last temperature came from.</summary>
        public string Source = "";

        public OvlCpuSensor()
        {
            string vendor = "", name = "";
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                    if (k != null) { vendor = k.GetValue("VendorIdentifier") as string ?? ""; name = k.GetValue("ProcessorNameString") as string ?? ""; }
            }
            catch { }
            _intel = vendor == "GenuineIntel";
            _tctlOffset = TctlOffset(name);
        }

        /// <summary>The first Ryzens report a raised value for their fans (AMD's own numbers, as in Linux' k10temp).</summary>
        internal static double TctlOffset(string cpu)
        {
            if (Regex.IsMatch(cpu, @"Ryzen \d (1600X|1700X|1800X)\b")) return 20;
            if (Regex.IsMatch(cpu, @"Ryzen \d 2700X\b")) return 10;
            return Regex.IsMatch(cpu, @"Threadripper (19|29)\d\d") ? 27 : 0;
        }

        /// <summary>AMD THM_TCON_CUR_TMP: eighths of a degree in the top 11 bits, 49 lower in the wide range.</summary>
        internal static double AmdTemp(uint raw) { return (raw >> 21) * 0.125 - ((raw & 0x80000) != 0 || (raw & 0x30000) == 0x30000 ? 49 : 0); }

        /// <summary>Intel: degrees below the limit in IA32_PACKAGE_THERM_STATUS, the limit in TEMPERATURE_TARGET. Null = not valid.</summary>
        internal static double? IntelTemp(ulong status, ulong target)
        {
            int limit = (int)(target >> 16) & 0xFF;
            return (status & 0x80000000) == 0 || limit < 60 ? (double?)null : limit - ((int)(status >> 16) & 0x7F);
        }

        public int? TempC()
        {
            bool busy;
            int? t = EcTemp(out busy);
            if (t.HasValue) { _ecWorks = true; Source = "controller"; Problem = ""; return t; }
            if (_ecWorks || busy) return null;
            double? v = PawnTemp();
            if (!v.HasValue || v.Value <= 0 || v.Value >= 125) return null;
            Source = "CPU sensor"; Problem = "";
            return (int)Math.Round(v.Value);
        }

        // ---- MSI laptop controller ----

        // busy: there is one, but another program (M-Helper) is talking to it.
        private int? EcTemp(out bool busy)
        {
            busy = false;
            if (_ec == null && !OpenEc()) return null;
            bool mine = false;
            try
            {
                // M-Helper's own lock: two programs at once would mix up the controller's answers.
                try { mine = _ecLock.WaitOne(500); } catch (AbandonedMutexException) { mine = true; }
                if (!mine) { busy = true; return null; }
                byte[] r = EcCall("Get_Data", 0x68);
                return r != null && r.Length > 1 && r[0] == 1 && r[1] > 0 && r[1] < 120 ? r[1] : (int?)null;
            }
            catch { CloseEc(); return null; }   // e.g. after sleep: opened again later
            finally { if (mine && _ecLock != null) try { _ecLock.ReleaseMutex(); } catch { } }
        }

        private byte[] EcCall(string method, byte address)
        {
            using (ManagementBaseObject p = _ec.GetMethodParameters(method))
            using (ManagementObject package = _ecPackage.CreateInstance())
            {
                var b = new byte[32]; b[0] = address;
                package["Bytes"] = b; p["Data"] = package;
                using (ManagementBaseObject r = _ec.InvokeMethod(method, p, null))
                using (var d = r == null ? null : r["Data"] as ManagementBaseObject) return d == null ? null : d["Bytes"] as byte[];
            }
        }

        // The same interface under two names: M-Helper's and the one MSI's software brings. Neither = the CPU's own sensor.
        private bool OpenEc()
        {
            if (DateTime.UtcNow < _ecNext) return false;
            _ecNext = DateTime.UtcNow.AddSeconds(RetrySec);
            foreach (string[] n in new[] { new[] { "MHelper_MsiAcpi", "MHelper_MsiPackage32" }, new[] { "MSI_ACPI", "Package_32" } })
            {
                try
                {
                    using (var q = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM " + n[0]))
                    using (ManagementObjectCollection found = q.Get())
                        foreach (ManagementBaseObject o in found) { if (_ec == null) _ec = o as ManagementObject; else o.Dispose(); }
                    if (_ec == null) continue;
                    _ecPackage = new ManagementClass(@"root\WMI", n[1], null);
                    if (_ecLock == null) _ecLock = OpenLock(@"Global\M-Helper.EcCall");
                    if (_ecLock != null) return true;
                }
                catch { }
                CloseEc();
            }
            return false;
        }

        private void CloseEc()
        {
            if (_ec != null) { _ec.Dispose(); _ec = null; }
            if (_ecPackage != null) { _ecPackage.Dispose(); _ecPackage = null; }
        }

        // ---- the CPU's own sensor ----

        private bool OpenPawn()
        {
            if (_pawn != null) return true;
            if (DateTime.UtcNow < _pawnNext) return false;
            _pawnNext = DateTime.UtcNow.AddSeconds(RetrySec);
            string why;
            _pawn = PawnIo.Open(_intel ? "IntelMSR.bin" : "RyzenSMU.bin", out why);
            Problem = why.Length > 0 ? "CPU temperature: " + why : "";
            return _pawn != null;
        }

        private double? PawnTemp()
        {
            if (!OpenPawn()) return null;
            ulong a, b;
            if (_intel) return _pawn.Read("ioctl_read_msr", 0x1B1, out a) && _pawn.Read("ioctl_read_msr", 0x1A2, out b) ? IntelTemp(a, b) : null;
            // The lock every hardware tool takes around these registers.
            if (_pciLock == null) _pciLock = OpenLock(@"Global\Access_PCI");
            if (_pciLock == null) return null;
            bool mine = false;
            try
            {
                try { mine = _pciLock.WaitOne(200); } catch (AbandonedMutexException) { mine = true; }
                return mine && _pawn.Read("ioctl_read_smu_register", 0x59800, out a) ? AmdTemp((uint)a) - _tctlOffset : (double?)null;
            }
            finally { if (mine) _pciLock.ReleaseMutex(); }
        }

        /// <summary>Intel package power since the last call (RAPL), or null: the first call, or an AMD CPU (Windows has that one).</summary>
        public double? IntelWatts()
        {
            ulong unit, e;
            if (!_intel || !OpenPawn() || !_pawn.Read("ioctl_read_msr", 0x606, out unit) || !_pawn.Read("ioctl_read_msr", 0x611, out e)) return null;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double sec = _energyAt == 0 ? 0 : (now - _energyAt) / (double)System.Diagnostics.Stopwatch.Frequency;
            double w = sec > 0 ? unchecked((uint)e - _energy) / (double)(1L << (int)((unit >> 8) & 0x1F)) / sec : 0;
            _energy = (uint)e; _energyAt = now;
            return sec > 0 && sec < 60 && w > 0 && w < 1000 ? w : (double?)null;   // after a minute the counter may have gone round
        }

        private static Mutex OpenLock(string name)
        {
            try { return Mutex.OpenExisting(name); } catch { }
            try
            {
                var s = new MutexSecurity();
                s.SetAccessRuleProtection(true, false);
                foreach (WellKnownSidType who in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
                    s.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(who, null), MutexRights.FullControl, AccessControlType.Allow));
                bool made;
                return new Mutex(false, name, out made, s);
            }
            catch { return null; }
        }

        public void Dispose()
        {
            CloseEc();
            if (_pawn != null) { _pawn.Dispose(); _pawn = null; }
            if (_ecLock != null) { _ecLock.Dispose(); _ecLock = null; }
            if (_pciLock != null) { _pciLock.Dispose(); _pciLock = null; }
        }
    }
}
