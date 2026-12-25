using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuLab
{
    // Data sources of the game overlay, ported from M-Helper 1.0.56 (same author). Running only while the overlay is on.
    // The GPU's own numbers are not here: the lab reads them for its window anyway (LabForm.Tick).

    internal sealed class OvlSnapshot
    {
        public double? CpuPercent, CpuPowerW;
        public int? CpuTempC, CpuMhz;      // clock: the fastest core right now
        public double? RamUsedGB, RamPercent;
        public int? GpuTempC, GpuMhz, GpuUsage, GpuVoltMv;
        public double? GpuPowerW, VramGB;
        public double? Fps;
        public double? FpsAvg;   // since the game was first seen, only while it is in front
        public string Api = "";
        public int GamePid;
        public bool InFront;     // the game is the window in front
    }

    // ---- Real-time ETW on Microsoft-Windows-DxgKrnl, Present_Info (id 184): presents per process ----
    // Also Microsoft-Windows-D3D9, Present start (id 1): only a program that draws with Direct3D 9 raises it.
    internal sealed class OvlEtwFps
    {
        private const string SessionName = "GpuCurveLabFpsSession";
        private static readonly Guid DxgKrnl = new Guid("802EC45A-1E99-4B83-9920-87C98277BA9D");
        private static readonly Guid D3D9 = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
        private const int D3D9Data1 = 0x783ACA0A;   // first 4 bytes of the provider id in an event record
        private const int TotalSize = 120 + 1024 + 1024, NameOff = 120;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint StartTraceW(out ulong handle, string name, IntPtr props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ControlTraceW(ulong handle, string name, IntPtr props, uint code);
        [DllImport("advapi32.dll")]
        private static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint ctrl, byte level, ulong matchAny, ulong matchAll, uint timeout, IntPtr enableParams);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern ulong OpenTraceW(IntPtr logfile);
        [DllImport("advapi32.dll")]
        private static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")]
        private static extern uint CloseTrace(ulong handle);

        private delegate void EventRecordCallback(IntPtr rec);
        private static EventRecordCallback _cb;   // kept alive for the native side

        /// <summary>One ETW session for the whole app. Use Acquire / Drain(id) / Release(id).</summary>
        public static readonly OvlEtwFps Shared = new OvlEtwFps();

        private readonly object _lk = new object();
        private readonly Dictionary<int, Dictionary<uint, int>> _consumers = new Dictionary<int, Dictionary<uint, int>>();
        private int _nextId;
        private readonly object _refLk = new object();

        private const int RetryMs = 15000;
        private int _startFailedAt;     // Environment.TickCount of the last failed start (under _refLk)

        private bool TryStart()
        {
            bool ok = Start();
            if (!ok) _startFailedAt = Environment.TickCount;
            return ok;
        }

        /// <summary>
        /// Registers a consumer (starts the session if needed) and returns its id. When ETW can't start now (see IsRunning /
        /// Error), the consumer stays registered and Drain tries again every 15 s.
        /// </summary>
        public int Acquire()
        {
            lock (_refLk)
            {
                int id;
                lock (_lk) { id = ++_nextId; _consumers[id] = new Dictionary<uint, int>(); }
                if (!_running) TryStart();
                return id;
            }
        }

        /// <summary>Unregisters a consumer; the session stops when nobody uses it.</summary>
        public void Release(int id)
        {
            if (id == 0) return;
            lock (_refLk)
            {
                int left;
                lock (_lk) { _consumers.Remove(id); left = _consumers.Count; }
                if (left == 0) Stop();
            }
        }
        private ulong _session;
        private ulong _trace;
        private Thread _thread;
        private IntPtr _logfile, _nameW;
        private readonly List<IntPtr> _filters = new List<IntPtr>();   // event filters handed to EnableTraceEx2, freed in Cleanup
        private bool _running;
        private EventHandler _exitHandler;

        public string Error = "";
        public bool IsRunning { get { return _running; } }

        private static IntPtr MakeProps()
        {
            IntPtr p = Marshal.AllocHGlobal(TotalSize);
            for (int i = 0; i < TotalSize; i += 8) Marshal.WriteInt64(p, i, 0);
            Marshal.WriteInt32(p, 0, TotalSize);              // WNODE_HEADER.BufferSize
            Marshal.WriteInt32(p, 44, 0x00020000);            // WNODE_FLAG_TRACED_GUID
            Marshal.WriteInt32(p, 40, 1);                     // ClientContext = QPC
            Marshal.WriteInt32(p, 64, 0x100 | 0x10000000 | 0x10);   // REAL_TIME | NO_PER_PROCESSOR_BUFFERING | USE_MS_FLUSH_TIMER
            Marshal.WriteInt32(p, 68, 200);                   // FlushTimer: 200 ms batches instead of the ~1 s default
            Marshal.WriteInt32(p, 116, NameOff);              // LoggerNameOffset
            return p;
        }

        private static uint StopByName()
        {
            IntPtr p = MakeProps();
            try { return ControlTraceW(0, SessionName, p, 1); }
            finally { Marshal.FreeHGlobal(p); }
        }

        // Present timestamps per pid for the in-game overlay's FPS (only while TimesWanted). The FPS is frames over the
        // time they span, so it no longer depends on when ETW hands a batch over: counting presents per overlay tick
        // with 200 ms batches swung 55-62 on a locked 60 (porkmanager #20, RTSS steady 60).
        // ProcessTrace without PROCESS_TRACE_MODE_RAW_TIMESTAMP gives the timestamp as FILETIME (100 ns, UTC).
        private volatile bool _timesWanted;
        private sealed class Stamps { public readonly Queue<long> Q = new Queue<long>(); public long Last, Total; }
        private readonly Dictionary<uint, Stamps> _times = new Dictionary<uint, Stamps>();
        private readonly Dictionary<uint, Stamps> _times9 = new Dictionary<uint, Stamps>();   // Direct3D 9 presents only
        private volatile bool _d3d9On;
        private const long KeepTicks = 20000000;   // 2 s

        public bool TimesWanted
        {
            get { return _timesWanted; }
            set { lock (_lk) { _timesWanted = value; if (!value) { _times.Clear(); _times9.Clear(); } } }
        }

        /// <summary>
        /// Whether the process draws its frames with Direct3D 9: at least half of its presents in the last 2 s came from the
        /// D3D9 runtime. Null when that can't be told (provider not available, no frames).
        /// </summary>
        public bool? DrawsWithD3D9(uint pid)
        {
            if (!_d3d9On) return null;
            lock (_lk)
            {
                Stamps all, d9;
                if (!_times.TryGetValue(pid, out all) || all.Q.Count < 2) return null;
                if (!_times9.TryGetValue(pid, out d9)) return false;
                long from = all.Last - KeepTicks;
                int n = 0;
                foreach (long ts in d9.Q) if (ts >= from) n++;
                return n * 2 >= all.Q.Count;
            }
        }

        private static void AddStamp(Dictionary<uint, Stamps> times, uint pid, long ts)
        {
            Stamps t;
            if (!times.TryGetValue(pid, out t))
            {
                if (times.Count >= 64) times.Clear();   // pids of closed programs
                t = new Stamps();
                times[pid] = t;
            }
            if (ts < t.Last) return;
            t.Q.Enqueue(ts);
            t.Last = ts;
            t.Total++;
            while (t.Q.Count > 1 && (ts - t.Q.Peek() > KeepTicks || t.Q.Count > 4096)) t.Q.Dequeue();
        }

        /// <summary>Frames of a process so far and the time of the last one (100 ns). False: none seen.</summary>
        public bool Progress(uint pid, out long frames, out long last)
        {
            lock (_lk)
            {
                Stamps t;
                bool ok = _times.TryGetValue(pid, out t);
                frames = ok ? t.Total : 0;
                last = ok ? t.Last : 0;
                return ok;
            }
        }

        /// <summary>FPS of a process from its present timestamps over the last ~1 s (null: too few, or none for 1.5 s).</summary>
        public double? FpsOf(uint pid)
        {
            long[] a;
            lock (_lk)
            {
                Stamps t;
                if (!_times.TryGetValue(pid, out t) || t.Q.Count < 2) return null;
                a = t.Q.ToArray();
            }
            long last = a[a.Length - 1];
            long age = DateTime.UtcNow.ToFileTimeUtc() - last;
            // Stopped presenting (loading / paused). An age that makes no sense means the stamps are not UTC FILETIME:
            // skip the check rather than lose the FPS.
            if (age > 15000000 && age < 36000000000L) return null;
            const long Window = 10000000;   // 1 s, like RivaTuner's default averaging
            int i = a.Length - 1;
            while (i > 0 && last - a[i - 1] <= Window) i--;
            int frames = a.Length - 1 - i;
            if (frames < 2) i = 0;   // under ~2 FPS: use the whole 2 s kept
            frames = a.Length - 1 - i;
            long span = last - a[i];
            if (frames < 1 || span <= 0) return null;
            return frames * 1e7 / span;
        }

        private void OnEvent(IntPtr r)
        {
            try
            {
                int id = (ushort)Marshal.ReadInt16(r, 40);
                uint pid = (uint)Marshal.ReadInt32(r, 12);
                if (id == 1 && Marshal.ReadInt32(r, 24) == D3D9Data1)
                {
                    lock (_lk) { if (_timesWanted) AddStamp(_times9, pid, Marshal.ReadInt64(r, 16)); }
                    return;
                }
                if (id != 184) return;
                lock (_lk)
                {
                    if (_timesWanted) AddStamp(_times, pid, Marshal.ReadInt64(r, 16));
                    foreach (Dictionary<uint, int> d in _consumers.Values)
                    {
                        int c;
                        d.TryGetValue(pid, out c);
                        d[pid] = c + 1;
                    }
                }
            }
            catch { }
        }

        // One provider, one event id.
        private uint EnableProvider(Guid provider, ulong keyword, short eventId)
        {
            IntPtr ev = Marshal.AllocHGlobal(6), desc = Marshal.AllocHGlobal(16), prm = Marshal.AllocHGlobal(48);
            _filters.Add(ev); _filters.Add(desc); _filters.Add(prm);
            Marshal.WriteByte(ev, 0, 1);
            Marshal.WriteByte(ev, 1, 0);
            Marshal.WriteInt16(ev, 2, 1);
            Marshal.WriteInt16(ev, 4, eventId);
            Marshal.WriteInt64(desc, 0, ev.ToInt64());
            Marshal.WriteInt32(desc, 8, 6);
            Marshal.WriteInt32(desc, 12, unchecked((int)0x80000200));
            for (int i = 0; i < 48; i += 8) Marshal.WriteInt64(prm, i, 0);
            Marshal.WriteInt32(prm, 0, 2);
            Marshal.WriteInt64(prm, 32, desc.ToInt64());
            Marshal.WriteInt32(prm, 40, 1);
            return EnableTraceEx2(_session, ref provider, 1, 4, keyword, 0, 0, prm);
        }

        public bool Start()
        {
            if (_running) return true;
            Error = "";
            try
            {
                StopByName();   // stale session of a crashed run
                IntPtr props = MakeProps();
                uint rc;
                try
                {
                    rc = StartTraceW(out _session, SessionName, props);
                    if (rc == 183) { StopByName(); rc = StartTraceW(out _session, SessionName, props); }
                    if (rc == 87)   // ms flush timer rejected: fall back to the default flush
                    {
                        Marshal.WriteInt32(props, 64, 0x100 | 0x10000000);
                        Marshal.WriteInt32(props, 68, 0);
                        rc = StartTraceW(out _session, SessionName, props);
                    }
                }
                finally { Marshal.FreeHGlobal(props); }
                if (rc != 0) { Error = rc == 5 ? string.Format("ETW session failed ({0}): run as administrator", rc) : string.Format("ETW session failed ({0})", rc); return false; }

                rc = EnableProvider(DxgKrnl, 0x8000000UL, 184);
                if (rc != 0) { Error = string.Format("ETW enable failed ({0})", rc); Cleanup(false); return false; }
                _d3d9On = EnableProvider(D3D9, 0x2UL, 1) == 0;   // only for the API label: the FPS works without it

                _cb = new EventRecordCallback(OnEvent);
                _logfile = Marshal.AllocHGlobal(448);   // EVENT_TRACE_LOGFILEW x64
                for (int i = 0; i < 448; i += 8) Marshal.WriteInt64(_logfile, i, 0);
                _nameW = Marshal.StringToHGlobalUni(SessionName);
                Marshal.WriteIntPtr(_logfile, 8, _nameW);
                Marshal.WriteInt32(_logfile, 28, 0x100 | 0x10000000);
                Marshal.WriteIntPtr(_logfile, 424, Marshal.GetFunctionPointerForDelegate(_cb));
                _trace = OpenTraceW(_logfile);
                if (_trace == ulong.MaxValue) { Error = "ETW open failed"; Cleanup(false); return false; }

                ulong th = _trace;
                _thread = new Thread(delegate () { try { ProcessTrace(new ulong[] { th }, 1, IntPtr.Zero, IntPtr.Zero); } catch { } });
                _thread.IsBackground = true;
                _thread.Name = "Overlay ETW";
                _thread.Start();

                _exitHandler = delegate { Stop(); };
                AppDomain.CurrentDomain.ProcessExit += _exitHandler;
                lock (_lk) { foreach (Dictionary<uint, int> d in _consumers.Values) d.Clear(); _times.Clear(); _times9.Clear(); }
                _running = true;
                return true;
            }
            catch (Exception ex)
            {
                Error = string.Format("ETW: {0}", ex.Message);
                try { Cleanup(false); } catch { }
                return false;
            }
        }

        /// <summary>Presents per pid since this consumer's last Drain.</summary>
        public Dictionary<uint, int> Drain(int id)
        {
            // Someone stopped our session from outside (e.g. a second copy of the app): start it again. A start that
            // failed is tried again too, or the FPS would stay dead until a settings change.
            Thread t = _thread;
            if (id != 0 && (!_running || (t != null && !t.IsAlive)))
            {
                lock (_refLk)
                {
                    t = _thread;
                    bool wanted;
                    lock (_lk) wanted = _consumers.ContainsKey(id);
                    if (_running && t != null && !t.IsAlive) { Cleanup(false); TryStart(); }
                    else if (!_running && wanted && unchecked((uint)(Environment.TickCount - _startFailedAt)) >= RetryMs) TryStart();
                }
            }
            lock (_lk)
            {
                Dictionary<uint, int> d;
                if (!_consumers.TryGetValue(id, out d)) return new Dictionary<uint, int>();
                _consumers[id] = new Dictionary<uint, int>();
                return d;
            }
        }

        public void Stop()
        {
            if (!_running && _trace == 0 && _session == 0) return;
            Cleanup(true);
        }

        private void Cleanup(bool joinThread)
        {
            _running = false;
            _d3d9On = false;
            if (_exitHandler != null)
            {
                try { AppDomain.CurrentDomain.ProcessExit -= _exitHandler; } catch { }
                _exitHandler = null;
            }
            try { StopByName(); } catch { }   // makes ProcessTrace return
            bool stopped = true;
            if (_thread != null)
            {
                if (joinThread && !_thread.Join(3000))
                {
                    // Still inside ProcessTrace: closing the trace handle also makes it return.
                    if (_trace != 0 && _trace != ulong.MaxValue) { try { CloseTrace(_trace); } catch { } _trace = 0; }
                    stopped = _thread.Join(2000);
                }
                _thread = null;
            }
            if (_trace != 0 && _trace != ulong.MaxValue) { try { CloseTrace(_trace); } catch { } }
            _trace = 0;
            _session = 0;
            // A thread that never left ProcessTrace may still read these: leak them rather than free memory in use.
            if (stopped) { Free(ref _logfile); Free(ref _nameW); foreach (IntPtr f in _filters) Marshal.FreeHGlobal(f); }
            else { _logfile = _nameW = IntPtr.Zero; }
            _filters.Clear();
        }

        private static void Free(ref IntPtr p)
        {
            if (p != IntPtr.Zero) { Marshal.FreeHGlobal(p); p = IntPtr.Zero; }
        }
    }

    // ---- Total CPU usage: busy time, like RTSS / Afterburner ----
    // Not "% Processor Utility" alone: it is scaled by clock / base clock, so a boosting CPU reads ~2x its busy time
    // (A18 9955HX in a game 12-16: Utility 85-97 % while the cores were ~40 % busy, Performance counter 213 %).
    // "% Processor Time" (and GetSystemTimes, same idle accounting) is busy time, but it read 1-2 % on porkmanager's
    // i7-12700H in a game while HWiNFO showed 14-15 % (#20). Suspected (not proven): Windows 11 22H2+ idle accounting,
    // reported on HWiNFO / AIDA64 forums. So also Utility / Performance: clock-scaled usage with the clock scale taken
    // back out, from another source. Healthy machines keep Time (A18 12-16: ratio 85-97 / 2.13 = 40-45 vs Time 35-44;
    // 9800X3D here: bursts of Time 3.6 / Utility 8.6 never reach the switch). The ratio is shown only after it was far
    // above Time for SwitchReads reads in a row, and Time comes back after as many reads that are not.
    internal sealed class OvlCpuMeter
    {
        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string src, IntPtr ud, out IntPtr q);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr q, string path, IntPtr ud, out IntPtr c);
        [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr q);
        [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr q);
        [StructLayout(LayoutKind.Sequential)] private struct FMT { public uint status; public double v; }
        [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(IntPtr c, uint fmt, out uint type, out FMT val);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr c, uint fmt, ref uint size, out uint count, IntPtr buf);
        private IntPtr _q, _c, _pw, _util, _perf;
        private bool _pwOk, _ratioOk;

        /// <summary>CPU package power from Windows' built-in energy meter (RAPL, works on AMD and Intel), or null.</summary>
        public double? PowerW;
        private bool _pdhOk;

        /// <summary>An overlay shows the CPU clock: read it too (two values per thread, so not without need).</summary>
        public bool WantMhz;
        /// <summary>
        /// Clock of the fastest core in MHz, or null. Per thread: "% Processor Performance" x its base clock. Task Manager's
        /// "Speed" is the same over all cores together, which hides the fast ones (A18 under load: 5000 there, cores
        /// 4350-5320). The base clock is read per thread as well: P- and E-cores of an Intel CPU have different ones.
        /// </summary>
        public int? Mhz;
        private IntPtr _corePerf, _coreBase, _arr;
        private uint _arrSize;
        private bool _mhzTried, _mhzOk;
        private readonly Dictionary<string, double> _base = new Dictionary<string, double>();
        private long _i0, _k0, _u0;
        private const int SwitchReads = 5;
        private int _streak;          // reads in a row that disagree with the source in use
        private bool _useRatio;

        public OvlCpuMeter()
        {
            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out _q) == 0)
                {
                    if (PdhAddEnglishCounterW(_q, @"\Processor Information(_Total)\% Processor Time", IntPtr.Zero, out _c) == 0)
                    {
                        _pdhOk = true;
                        _pwOk = PdhAddEnglishCounterW(_q, @"\Energy Meter(RAPL_Package0_PKG)\Power", IntPtr.Zero, out _pw) == 0;
                        _ratioOk = PdhAddEnglishCounterW(_q, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out _util) == 0
                            && PdhAddEnglishCounterW(_q, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out _perf) == 0;
                        PdhCollectQueryData(_q);
                    }
                    else { PdhCloseQuery(_q); _q = IntPtr.Zero; }
                }
            }
            catch { _pdhOk = false; }
            GetSystemTimes(out _i0, out _k0, out _u0);
        }

        private static double? Get(IntPtr c, bool noCap)
        {
            uint ty; FMT f;
            if (c == IntPtr.Zero) return null;
            uint rc = PdhGetFormattedCounterValue(c, 0x200 | (noCap ? 0x8000u : 0u), out ty, out f);   // DOUBLE (| NOCAP100)
            if (rc == 0 && (f.status == 0 || f.status == 1) && !double.IsNaN(f.v) && !double.IsInfinity(f.v)) return f.v;
            return null;
        }

        /// <summary>Which value Read() returns: Time, unless it stayed far below Utility / Performance (see the class note).</summary>
        internal double? Pick(double? time, double? util, double? perf, double? sysTimes)
        {
            double? ratio = util.HasValue && perf.HasValue && perf.Value >= 5 ? util.Value * 100.0 / perf.Value : (double?)null;
            double? busy = time ?? sysTimes;
            bool timeLow = ratio.HasValue && (!busy.HasValue || ratio.Value >= busy.Value * 2 + 5);
            if (!ratio.HasValue) { _useRatio = false; _streak = 0; }
            else if (timeLow != _useRatio) { if (++_streak >= SwitchReads || !busy.HasValue) { _useRatio = timeLow; _streak = 0; } }
            else _streak = 0;
            return _useRatio ? ratio : busy;
        }

        public double? Read()
        {
            double? time = null, util = null, perf = null;
            if (_pdhOk)
            {
                try
                {
                    if (WantMhz && !_mhzTried)
                    {
                        _mhzTried = true;   // its first value comes with the next read
                        _mhzOk = PdhAddEnglishCounterW(_q, @"\Processor Information(*)\% Processor Performance", IntPtr.Zero, out _corePerf) == 0
                              && PdhAddEnglishCounterW(_q, @"\Processor Information(*)\Processor Frequency", IntPtr.Zero, out _coreBase) == 0;
                    }
                    PdhCollectQueryData(_q);
                    time = Get(_c, false);
                    Mhz = WantMhz && _mhzOk ? FastestCore() : null;
                    if (_ratioOk) { util = Get(_util, true); perf = Get(_perf, true); }
                    PowerW = null;
                    double? pw = _pwOk ? Get(_pw, true) : null;
                    if (pw.HasValue && pw.Value > 0 && pw.Value < 1000000) PowerW = pw.Value / 1000.0;   // milliwatts
                }
                catch { }
            }
            long i1, k1, u1;
            GetSystemTimes(out i1, out k1, out u1);
            double? sys = null;
            double tot = (k1 - _k0) + (u1 - _u0), idle = i1 - _i0;
            if (tot > 0) sys = (tot - idle) * 100.0 / tot;
            _i0 = i1; _k0 = k1; _u0 = u1;
            double? v = Pick(time, util, perf, sys);
            if (v == null) return null;
            return Math.Max(0.0, Math.Min(100.0, v.Value));
        }

        private int? FastestCore()
        {
            _base.Clear();
            EachThread(_coreBase, (name, mhz) => { if (mhz > 100 && mhz < 20000) _base[name] = mhz; });
            double top = 0;
            EachThread(_corePerf, (name, perf) =>
            {
                double b;
                if (perf > 0 && perf < 1000 && _base.TryGetValue(name, out b)) top = Math.Max(top, perf * b / 100.0);
            });
            return top > 0 ? (int?)Math.Round(top) : null;
        }

        // Values of a "(*)" counter per thread ("0,0", "0,1"...), without the _Total ones.
        private void EachThread(IntPtr counter, Action<string, double> use)
        {
            const uint Fmt = 0x200 | 0x8000;   // DOUBLE | NOCAP100
            uint size = _arrSize, count;
            uint rc = PdhGetFormattedCounterArrayW(counter, Fmt, ref size, out count, _arr);
            if (rc == 0x800007D2)   // PDH_MORE_DATA
            {
                if (_arr != IntPtr.Zero) Marshal.FreeHGlobal(_arr);
                _arr = IntPtr.Zero;
                _arrSize = size + 1024;
                _arr = Marshal.AllocHGlobal((int)_arrSize);
                size = _arrSize;
                rc = PdhGetFormattedCounterArrayW(counter, Fmt, ref size, out count, _arr);
            }
            if (rc != 0) return;
            int itemSize = IntPtr.Size + Marshal.SizeOf(typeof(FMT));   // PDH_FMT_COUNTERVALUE_ITEM_W: name, value
            for (int i = 0; i < count; i++)
            {
                IntPtr it = new IntPtr(_arr.ToInt64() + (long)i * itemSize);
                string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(it));
                if (name == null || name.IndexOf("_Total", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                FMT v = (FMT)Marshal.PtrToStructure(new IntPtr(it.ToInt64() + IntPtr.Size), typeof(FMT));
                if ((v.status == 0 || v.status == 1) && !double.IsNaN(v.v)) use(name, v.v);
            }
        }

        public void Close()
        {
            if (_q != IntPtr.Zero) { try { PdhCloseQuery(_q); } catch { } _q = IntPtr.Zero; }
            if (_arr != IntPtr.Zero) { Marshal.FreeHGlobal(_arr); _arr = IntPtr.Zero; _arrSize = 0; }
            _pdhOk = false;
        }
    }

    // ---- Graphics API of a process from its loaded modules, cached per pid ----
    // A loaded DLL is not proof of use: overlays, capture tools and drivers load d3d12.dll / vulkan-1.dll / d3d9.dll into
    // games that never draw with them (porkmanager #20: STALKER Anomaly, DX11, showed "DX12"; RTSS said Direct3D11).
    // D3D12Core.dll is loaded only when a D3D12 device is created (checked 12-18 on Windows 11 with RTSS injected:
    // LoadLibrary("d3d12.dll") alone does not load it; a DX11 app with a swap chain loads neither). Unclear cases
    // return "" and the overlay shows "FPS": a wrong label is worse than none.
    // D3D12Core.dll can also sit in a DX9 game (porkmanager #20: the same game in its DX9 mode showed "DX12"), so DX9 is
    // decided by who sends the frames (OvlEtwFps.DrawsWithD3D9), not by the DLLs. DXVK's own d3d9.dll sends no such event.
    internal sealed class OvlApiDetector
    {
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("psapi.dll", SetLastError = true)] private static extern bool EnumProcessModulesEx(IntPtr h, IntPtr[] mods, int cb, out int needed, uint filter);
        [DllImport("psapi.dll", CharSet = CharSet.Unicode)] private static extern uint GetModuleBaseNameW(IntPtr h, IntPtr mod, StringBuilder sb, uint size);

        private sealed class Entry { public string Api; public bool? D3D9; public DateTime Next; }
        private readonly Dictionary<uint, Entry> _cache = new Dictionary<uint, Entry>();
        private int _cacheAt;

        // Before Windows 11 / the Agility SDK, d3d12.dll held the whole runtime and there is no D3D12Core.dll.
        private static readonly bool HasD3D12Core = File.Exists(Path.Combine(Environment.SystemDirectory, "D3D12Core.dll"));

        /// <param name="d3d9">The frames come from Direct3D 9 (null = can't tell, see OvlEtwFps.DrawsWithD3D9).</param>
        public string Get(uint pid, bool? d3d9)
        {
            // Windows reuses process ids: forget results after 30 s.
            int nowTick = Environment.TickCount;
            if (_cache.Count == 0 || unchecked(nowTick - _cacheAt) > 30000) { _cache.Clear(); _cacheAt = nowTick; }
            Entry e;
            DateTime now = DateTime.UtcNow;
            if (_cache.TryGetValue(pid, out e) && now < e.Next && e.D3D9 == d3d9) return e.Api;
            string mods;
            string api = Detect(pid, out mods);
            if (d3d9 == true) api = "DX9";
            else if (d3d9 == null && api == "DX12" && mods != null && mods.IndexOf("d3d9.dll", StringComparison.Ordinal) >= 0) api = "";
            if (_cache.Count > 64) _cache.Clear();
            // Modules load late (a launcher, a renderer picked after the menu): look again every 10 s, every 4 s while unknown.
            _cache[pid] = new Entry { Api = api, D3D9 = d3d9, Next = now.AddSeconds(api.Length > 0 ? 10 : 4) };
            return api;
        }

        /// <summary>The API label from the graphics DLLs a process has loaded (lower-case base names).</summary>
        internal static string Decide(ICollection<string> m, bool hasCoreDll)
        {
            bool d12 = hasCoreDll ? m.Contains("d3d12core.dll") : m.Contains("d3d12.dll");
            bool d11 = m.Contains("d3d11.dll"), on12 = m.Contains("d3d11on12.dll");
            bool vk = m.Contains("vulkan-1.dll"), d9 = m.Contains("d3d9.dll"), gl = m.Contains("opengl32.dll");
            if (d12 && (!d11 || on12) && !vk) return "DX12";   // 11on12 = a DX12 game drawing some parts with D3D11
            if (vk && !d12) return "Vulkan";                    // also DXVK (its own d3d11.dll on Vulkan), as RTSS shows it
            if (d11 && !d12) return "DX11";
            if (d12 || d11) return "";                          // D3D12 device next to D3D11 / Vulkan: can't tell which draws
            if (d9) return "DX9";
            if (gl) return "OpenGL";
            return "";
        }

        private static string Detect(uint pid, out string mods)
        {
            mods = null;
            IntPtr h = IntPtr.Zero;
            try
            {
                h = OpenProcess(0x0410, false, pid);   // QUERY_INFORMATION | VM_READ
                if (h == IntPtr.Zero) return "";
                IntPtr[] list = new IntPtr[1024];
                int needed;
                if (!EnumProcessModulesEx(h, list, list.Length * IntPtr.Size, out needed, 0x03)) return "";   // LIST_MODULES_ALL
                int n = Math.Min(list.Length, needed / IntPtr.Size);
                HashSet<string> found = new HashSet<string>();
                StringBuilder sb = new StringBuilder(260);
                for (int i = 0; i < n; i++)
                {
                    sb.Length = 0;
                    if (GetModuleBaseNameW(h, list[i], sb, 260) == 0) continue;
                    string nm = sb.ToString().ToLowerInvariant();
                    if (nm == "d3d12.dll" || nm == "d3d12core.dll" || nm == "d3d11.dll" || nm == "d3d11on12.dll" || nm == "vulkan-1.dll"
                        || nm == "d3d9.dll" || nm == "opengl32.dll" || nm == "dxgi.dll")
                        found.Add(nm);
                }
                List<string> sorted = new List<string>(found);
                sorted.Sort(StringComparer.Ordinal);
                mods = string.Join(" ", sorted.ToArray());
                return Decide(found, HasD3D12Core);
            }
            catch { return ""; }
            finally { if (h != IntPtr.Zero) CloseHandle(h); }
        }
    }

    /// <summary>
    /// Average FPS per game: its frames over the time they span while it is in front (frame timestamps, not overlay ticks: ETW
    /// hands frames over in late batches). Alt-tab, a loading screen without frames and sleep don't count; coming back goes on with the same average. Forgotten when the overlay stops, so turning it off and on
    /// starts a new measurement.
    /// </summary>
    internal sealed class OvlFpsAverage
    {
        private sealed class Sum { public double Frames, Sec; }
        private readonly Dictionary<string, Sum> _games = new Dictionary<string, Sum>();
        private const double MaxGapSec = 3.0;   // longer without a frame: loading or sleep, not a slow game
        private const double MinSec = 3.0;      // no number from the first moments

        public void Add(uint pid, string name, long frames, double sec)
        {
            if (frames <= 0 || sec <= 0 || sec > MaxGapSec) return;
            if (_games.Count >= 32) _games.Clear();
            string key = pid + " " + name;   // Windows reuses process ids
            Sum s;
            if (!_games.TryGetValue(key, out s)) _games[key] = s = new Sum();
            s.Frames += frames;
            s.Sec += sec;
        }

        public double? Get(uint pid, string name)
        {
            Sum s;
            return _games.TryGetValue(pid + " " + name, out s) && s.Sec >= MinSec ? s.Frames / s.Sec : (double?)null;
        }

        public void Clear() { _games.Clear(); }
    }

    // ---- Ties it together: one Sample() per overlay tick ----
    internal sealed class OvlSampler : IDisposable
    {
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        private const double MinFps = 5.0;

        private sealed class Win { public double Dt; public Dictionary<uint, int> Counts; }

        private readonly object _gate = new object();   // Sample runs on a background thread, the rest on the UI thread
        private readonly OvlEtwFps _etw = OvlEtwFps.Shared;
        private int _etwId;
        private readonly OvlApiDetector _api = new OvlApiDetector();
        private readonly Queue<Win> _win = new Queue<Win>();
        private readonly OvlFpsAverage _avg = new OvlFpsAverage();
        private uint _frontBefore;   // game in front at the last tick (0 = none), its frames and last frame time then
        private long _framesBefore, _frameAt;
        private readonly Dictionary<uint, string> _names = new Dictionary<uint, string>();
        private int _namesAt;
        private OvlCpuMeter _cpu;
        private OvlCpuSensor _sensor;
        private Stopwatch _sw;
        private double _last;
        private bool _started;
        private readonly uint _self = (uint)Process.GetCurrentProcess().Id;
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMSTAT { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirt, AvailVirt, AvailExt; }
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMSTAT m);

        /// <summary>A running overlay shows the CPU clock.</summary>
        public bool WantCpuMhz;
        public bool WantCpuTemp, WantCpuPower;
        /// <summary>Name what the game draws with: needs the list of the DLLs it has loaded.</summary>
        public bool WantApi;

        public string EtwError { get { return _etw.Error; } }
        /// <summary>Why there is no CPU temperature ("" = fine).</summary>
        public string SensorProblem { get { OvlCpuSensor c = _sensor; return c == null ? "" : c.Problem; } }
        public bool EtwRunning { get { return _etw.IsRunning; } }

        public void Start() { lock (_gate) StartLocked(); }

        private void StartLocked()
        {
            if (_started) return;
            _started = true;
            _cpu = new OvlCpuMeter();
            _win.Clear();
            _avg.Clear();
            _etwId = _etw.Acquire();
            _etw.TimesWanted = _etwId != 0;
            _sw = Stopwatch.StartNew();
            _last = 0;
        }

        public void Stop() { lock (_gate) StopLocked(); }

        private void StopLocked()
        {
            if (!_started) return;
            _started = false;
            if (_etwId != 0) _etw.TimesWanted = false;
            _etw.Release(_etwId);
            _etwId = 0;
            if (_cpu != null) { _cpu.Close(); _cpu = null; }
            if (_sensor != null) { _sensor.Dispose(); _sensor = null; }
            _win.Clear();
            _names.Clear();
        }

        public void Dispose() { Stop(); }

        private string NameOf(uint pid)
        {
            // Windows reuses process ids: forget names after 30 s.
            int nowTick = Environment.TickCount;
            if (_names.Count == 0 || unchecked(nowTick - _namesAt) > 30000) { _names.Clear(); _namesAt = nowTick; }
            string n;
            if (_names.TryGetValue(pid, out n)) return n;
            n = "";
            try { using (Process p = Process.GetProcessById((int)pid)) n = p.ProcessName.ToLowerInvariant(); } catch { }
            if (_names.Count > 128) _names.Clear();
            _names[pid] = n;
            return n;
        }

        // Windows' own shell draws frames too (tray / Start / search flyouts animate): never treat it as a game.
        private static readonly string[] ShellProcs =
        {
            "dwm", "explorer", "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchapp", "textinputhost",
            "lockapp", "shellhost", "widgets", "widgetboard", "systemsettings", "applicationframehost", "screenclippinghost", "snippingtool"
        };

        private bool IsIgnored(uint pid) { return pid == _self || Array.IndexOf(ShellProcs, NameOf(pid)) >= 0; }

        /// <summary>Takes one reading (a few ms, more when a driver is slow): called on a background thread.</summary>
        public OvlSnapshot Sample() { lock (_gate) return SampleLocked(); }

        private OvlSnapshot SampleLocked()
        {
            OvlSnapshot s = new OvlSnapshot();
            if (!_started) return s;

            double now = _sw.Elapsed.TotalSeconds;
            double dt = Math.Max(0.05, now - _last);
            _last = now;
            try
            {
                MEMSTAT m = new MEMSTAT { Length = (uint)Marshal.SizeOf(typeof(MEMSTAT)) };
                if (GlobalMemoryStatusEx(ref m) && m.TotalPhys > 0)
                {
                    double used = m.TotalPhys - m.AvailPhys;
                    s.RamUsedGB = used / 1073741824.0;
                    s.RamPercent = used * 100.0 / m.TotalPhys;
                }
            }
            catch { }
            _win.Enqueue(new Win { Dt = dt, Counts = _etwId != 0 ? _etw.Drain(_etwId) : new Dictionary<uint, int>() });
            double span = 0;
            foreach (Win w in _win) span += w.Dt;
            // ~2 s window: one late/early ETW batch moves the reading by ~10%, not to 0 or double
            while (_win.Count > 1 && span - _win.Peek().Dt >= 1.95) span -= _win.Dequeue().Dt;
            Dictionary<uint, int> tot = new Dictionary<uint, int>();
            foreach (Win w in _win)
                foreach (KeyValuePair<uint, int> kv in w.Counts)
                {
                    int c; tot.TryGetValue(kv.Key, out c);
                    tot[kv.Key] = c + kv.Value;
                }

            // game = foreground process if it presents >= 5/s, else the busiest non-DWM, non-self presenter
            uint game = 0; double fps = 0;
            uint fg = 0;
            try { IntPtr fw = GetForegroundWindow(); if (fw != IntPtr.Zero) GetWindowThreadProcessId(fw, out fg); } catch { }
            int fc;
            if (fg != 0 && tot.TryGetValue(fg, out fc) && fc / span >= MinFps && !IsIgnored(fg))
            {
                game = fg; fps = fc / span;
            }
            else
            {
                foreach (KeyValuePair<uint, int> kv in tot)
                {
                    double r = kv.Value / span;
                    if (r < MinFps || r <= fps) continue;
                    if (IsIgnored(kv.Key)) continue;
                    game = kv.Key; fps = r;
                }
            }

            if (game != 0)
            {
                s.GamePid = (int)game;
                // Presents per tick only pick the game; the shown FPS comes from the present timestamps (see OvlEtwFps).
                s.Fps = _etw.FpsOf(game) ?? fps;
                if (WantApi) s.Api = _api.Get(game, _etw.DrawsWithD3D9(game));
                if (game == fg)
                {
                    long n, at;
                    if (_etw.Progress(game, out n, out at))
                    {
                        // From one tick in front to the next. Not from before it came to the front.
                        if (_frontBefore == game) _avg.Add(game, NameOf(game), n - _framesBefore, (at - _frameAt) / 1e7);
                        _framesBefore = n;
                        _frameAt = at;
                    }
                    s.FpsAvg = _avg.Get(game, NameOf(game));
                }
            }

            _frontBefore = game == fg ? game : 0;
            s.InFront = _frontBefore != 0;

            if (_cpu != null)
            {
                _cpu.WantMhz = WantCpuMhz;
                s.CpuPercent = _cpu.Read(); s.CpuPowerW = _cpu.PowerW; s.CpuMhz = _cpu.Mhz;
            }
            // Asked only when it is drawn, and once at the start: the settings window says what is missing.
            if ((WantCpuTemp || WantCpuPower) && (s.InFront || _sensor == null))
            {
                if (_sensor == null) _sensor = new OvlCpuSensor();
                if (WantCpuTemp) s.CpuTempC = _sensor.TempC();
                if (WantCpuPower && !s.CpuPowerW.HasValue) s.CpuPowerW = _sensor.IntelWatts();
            }

            return s;
        }
    }
}
