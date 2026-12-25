using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuLab
{
    /// <summary>
    /// GPU load through the CUDA driver API (nvcuda.dll): always runs on the NVIDIA GPU (no Optimus/iGPU choice),
    /// no toolkit needed (the driver compiles the PTX below). Each launch does a fixed amount of FMA + integer work per
    /// thread and writes one value; every result is compared with the first launch's, so any mismatch = a compute error
    /// (what an undervolt that is too deep produces). Duty cycle 0..1 sets how much of each window (WindowMs) is busy.
    /// Runs in the CUDA helper process (CudaHelper), never in the lab itself: the lab uses CudaLoad (see HelperLink).
    /// </summary>
    internal sealed class CudaWorker : IDisposable
    {
        [DllImport("nvcuda.dll")] private static extern int cuInit(uint flags);
        [DllImport("nvcuda.dll")] private static extern int cuDeviceGet(out int dev, int ordinal);
        [DllImport("nvcuda.dll")] private static extern int cuDeviceGetName(byte[] name, int len, int dev);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxCreate_v2")] private static extern int cuCtxCreate(out IntPtr ctx, uint flags, int dev);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxDestroy_v2")] private static extern int cuCtxDestroy(IntPtr ctx);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxPushCurrent_v2")] private static extern int cuCtxPushCurrent(IntPtr ctx);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxPopCurrent_v2")] private static extern int cuCtxPopCurrent(out IntPtr ctx);
        [DllImport("nvcuda.dll")] private static extern int cuCtxSynchronize();
        [DllImport("nvcuda.dll")] private static extern int cuModuleLoadData(out IntPtr mod, byte[] image);
        [DllImport("nvcuda.dll")] private static extern int cuModuleGetFunction(out IntPtr fn, IntPtr mod, string name);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemAlloc_v2")] private static extern int cuMemAlloc(out ulong dptr, UIntPtr size);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemFree_v2")] private static extern int cuMemFree(ulong dptr);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemcpyDtoH_v2")] private static extern int cuMemcpyDtoH(uint[] dst, ulong src, UIntPtr size);
        [DllImport("nvcuda.dll")] private static extern int cuLaunchKernel(IntPtr f, uint gx, uint gy, uint gz, uint bx, uint by, uint bz,
                                                                            uint shared, IntPtr stream, IntPtr[] args, IntPtr extra);

        /// <summary>One launch and one duty window. The film next to it gets nothing while a launch runs: at 25 ms in 100 (until 0.3.16) its pictures
        /// came 34 ms apart with stops of up to 400 ms (RTX 5070).</summary>
        private const double LaunchMs = 6, WindowMs = 30;
        private const uint Blocks = 2048, Threads = 256, N = Blocks * Threads;

        // 8 independent FMA chains + an integer hash per thread; values stay finite (each chain converges), so the bits of
        // all 8 chains are folded into the hash every iteration: a wrong result at any step changes the final value. (Until
        // 0.3.2 only 2 were: a flip in the other 6 decayed back to the fixed point and was gone by the end of the launch.)
        private const string Ptx = @"
.version 7.0
.target sm_52
.address_size 64
.visible .entry burn(.param .u64 outp, .param .u32 iters)
{
 .reg .pred %p;
 .reg .b32 %r<12>;
 .reg .f32 %f<12>;
 .reg .b64 %rd<5>;
 ld.param.u64 %rd1, [outp];
 cvta.to.global.u64 %rd1, %rd1;
 ld.param.u32 %r1, [iters];
 mov.u32 %r2, %ctaid.x;
 mov.u32 %r3, %ntid.x;
 mov.u32 %r4, %tid.x;
 mad.lo.u32 %r5, %r2, %r3, %r4;
 cvt.rn.f32.u32 %f1, %r5;
 mul.f32 %f1, %f1, 0f358637BD;
 add.f32 %f2, %f1, 0f3F800000;
 add.f32 %f3, %f1, 0f3F000000;
 add.f32 %f4, %f1, 0f3E800000;
 add.f32 %f5, %f1, 0f3E000000;
 add.f32 %f6, %f1, 0f3D800000;
 add.f32 %f7, %f1, 0f3D000000;
 add.f32 %f8, %f1, 0f3C800000;
 add.f32 %f9, %f1, 0f3C000000;
 mov.u32 %r6, %r5;
 mov.u32 %r7, 0;
LOOP:
 fma.rn.f32 %f2, %f2, 0f3F7FF972, 0f3C23D70A;
 fma.rn.f32 %f3, %f3, 0f3F7FF2E5, 0f3C23D70A;
 fma.rn.f32 %f4, %f4, 0f3F7FEC57, 0f3C23D70A;
 fma.rn.f32 %f5, %f5, 0f3F7FE5C9, 0f3C23D70A;
 fma.rn.f32 %f6, %f6, 0f3F7FDF3B, 0f3C23D70A;
 fma.rn.f32 %f7, %f7, 0f3F7FD8AE, 0f3C23D70A;
 fma.rn.f32 %f8, %f8, 0f3F7FD220, 0f3C23D70A;
 fma.rn.f32 %f9, %f9, 0f3F7FCB92, 0f3C23D70A;
 mad.lo.u32 %r6, %r6, 1664525, 1013904223;
 mov.b32 %r9, %f2;
 xor.b32 %r6, %r6, %r9;
 mov.b32 %r10, %f9;
 add.u32 %r6, %r6, %r10;
 mov.b32 %r9, %f3;
 mov.b32 %r10, %f4;
 xor.b32 %r9, %r9, %r10;
 mov.b32 %r10, %f5;
 mov.b32 %r11, %f6;
 xor.b32 %r10, %r10, %r11;
 add.u32 %r6, %r6, %r9;
 mov.b32 %r9, %f7;
 mov.b32 %r11, %f8;
 xor.b32 %r9, %r9, %r11;
 xor.b32 %r6, %r6, %r10;
 add.u32 %r6, %r6, %r9;
 xor.b32 %r6, %r6, %r7;
 add.u32 %r7, %r7, 1;
 setp.lt.u32 %p, %r7, %r1;
 @%p bra LOOP;
 add.f32 %f2, %f2, %f3;
 add.f32 %f4, %f4, %f5;
 add.f32 %f6, %f6, %f7;
 add.f32 %f8, %f8, %f9;
 add.f32 %f2, %f2, %f4;
 add.f32 %f6, %f6, %f8;
 add.f32 %f2, %f2, %f6;
 mov.b32 %r8, %f2;
 xor.b32 %r8, %r8, %r6;
 mul.wide.u32 %rd2, %r5, 4;
 add.u64 %rd3, %rd1, %rd2;
 st.global.u32 [%rd3], %r8;
 ret;
}
";

        private IntPtr _ctx, _mod, _fn;
        private ulong _buf;
        private uint[] _ref, _got = new uint[N];
        private uint _iters = 20000;
        private Thread _thread;
        private volatile bool _stop;
        private double _duty = 1.0;

        public string Error { get; private set; }
        public string DeviceName { get; private set; }
        public long Launches;
        public long Mismatches;          // launches whose output differed from the reference
        public string LastCudaError;     // a failed launch (driver reset / TDR) ends the load
        public bool Running { get { return _thread != null && _thread.IsAlive; } }

        public double Duty { get { return _duty; } set { _duty = Math.Max(0.05, Math.Min(1.0, value)); } }
        /// <summary>True = no launches at all (cold-check cool-down). Even the lowest duty runs one launch per
        /// window, which kept the GPU near 40 W instead of idle.</summary>
        public volatile bool Paused;

        public bool Open()
        {
            try
            {
                int dev; int e;
                if ((e = cuInit(0)) != 0) { Error = "cuInit " + e; return false; }
                if ((e = cuDeviceGet(out dev, 0)) != 0) { Error = "no CUDA device (" + e + ")"; return false; }
                byte[] nb = new byte[128];
                if (cuDeviceGetName(nb, nb.Length, dev) == 0) DeviceName = Encoding.ASCII.GetString(nb).TrimEnd('\0');
                if ((e = cuCtxCreate(out _ctx, 0, dev)) != 0) { Error = "cuCtxCreate " + e; return false; }
                // the new context is current on this thread: popped on every way out, not only on success (audit F-26)
                try
                {
                    if ((e = cuModuleLoadData(out _mod, Encoding.ASCII.GetBytes(Ptx + "\0"))) != 0) { Error = "PTX load " + e; return false; }
                    if ((e = cuModuleGetFunction(out _fn, _mod, "burn")) != 0) { Error = "no kernel " + e; return false; }
                    if ((e = cuMemAlloc(out _buf, (UIntPtr)(N * 4))) != 0) { Error = "cuMemAlloc " + e; return false; }
                    return true;
                }
                finally { IntPtr dummy; cuCtxPopCurrent(out dummy); }
            }
            catch (DllNotFoundException) { Error = "nvcuda.dll not found"; return false; }
        }

        /// <summary>Runs one launch and returns ms; sets the reference on first call. Context must be current.</summary>
        private double LaunchOnce(bool check)
        {
            var sw = Stopwatch.StartNew();
            GCHandle hb = GCHandle.Alloc(_buf, GCHandleType.Pinned), hi = GCHandle.Alloc(_iters, GCHandleType.Pinned);
            int e;
            try
            {
                e = cuLaunchKernel(_fn, Blocks, 1, 1, Threads, 1, 1, 0, IntPtr.Zero,
                                   new[] { hb.AddrOfPinnedObject(), hi.AddrOfPinnedObject() }, IntPtr.Zero);
                if (e == 0) e = cuCtxSynchronize();
            }
            finally { hb.Free(); hi.Free(); }
            if (e != 0) throw new InvalidOperationException("CUDA error " + e);
            Interlocked.Increment(ref Launches);
            if (check)
            {
                if ((e = cuMemcpyDtoH(_got, _buf, (UIntPtr)(N * 4))) != 0) throw new InvalidOperationException("CUDA copy error " + e);
                if (_ref == null) _ref = (uint[])_got.Clone();
                else
                    for (int i = 0; i < N; i++)
                        if (_got[i] != _ref[i]) { Interlocked.Increment(ref Mismatches); break; }
            }
            return sw.Elapsed.TotalMilliseconds;
        }

        public void Start()
        {
            if (Running || _ctx == IntPtr.Zero) return;
            _stop = false; LastCudaError = null;
            _thread = new Thread(Loop) { IsBackground = true, Name = "CudaWorker", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        /// <summary>False = the worker is still inside the driver (a hung GPU waiting for its reset).</summary>
        public bool Stop()
        {
            _stop = true;
            Thread t = _thread;
            bool ended = t == null || t.Join(3000);
            _thread = null;
            return ended;
        }

        private void Loop()
        {
            cuCtxPushCurrent(_ctx);
            try
            {
                // Calibrate: one launch ~LaunchMs so the duty cycle is smooth and the reference stays fixed.
                if (_ref == null)
                {
                    double ms = LaunchOnce(false);
                    ms = LaunchOnce(false);
                    _iters = (uint)Math.Max(2000, Math.Min(2000000, _iters * LaunchMs / Math.Max(.2, ms)));
                    LaunchOnce(true);
                }
                while (!_stop)
                {
                    if (Paused) { Thread.Sleep(50); continue; }
                    var win = Stopwatch.StartNew();
                    double busy = WindowMs * _duty;
                    // every launch is compared: an unchecked one's error was overwritten by the next launch. The 2 MB
                    // copy + compare is ~1-2 ms; the film next to it uses that time.
                    while (!_stop && win.Elapsed.TotalMilliseconds < busy)
                        LaunchOnce(true);
                    double rest = WindowMs - win.Elapsed.TotalMilliseconds;
                    if (!_stop && rest > 1) Thread.Sleep((int)rest);
                }
            }
            catch (Exception ex) { LastCudaError = ex.Message; }
            finally { IntPtr d; cuCtxPopCurrent(out d); }
        }

        public void ResetReference() { _ref = null; Interlocked.Exchange(ref Mismatches, 0); }

        /// <summary>Calibrate and take the reference result now (call with a known-good / stock curve). False + LastCudaError on failure.</summary>
        public bool Prepare()
        {
            if (_ctx == IntPtr.Zero || Running) return false;
            cuCtxPushCurrent(_ctx);
            try
            {
                _ref = null;
                double ms = LaunchOnce(false);
                ms = LaunchOnce(false);
                _iters = (uint)Math.Max(2000, Math.Min(2000000, _iters * LaunchMs / Math.Max(.2, ms)));
                LaunchOnce(true);
                LaunchOnce(true);   // second compare: the reference itself must repeat
                if (Interlocked.Exchange(ref Mismatches, 0) != 0) { LastCudaError = "results differ even at stock settings"; _ref = null; return false; }
                return true;
            }
            catch (Exception ex) { LastCudaError = ex.Message; return false; }
            finally { IntPtr d; cuCtxPopCurrent(out d); }
        }

        public void Dispose()
        {
            // A worker still blocked in the driver (driver reset taking longer than the wait) keeps using the context and
            // the buffer: freeing them under it can take the app down. Leak them instead; the driver reset frees them
            // (audit F-11).
            bool ended = Stop();
            try
            {
                if (ended && _ctx != IntPtr.Zero)
                {
                    if (cuCtxPushCurrent(_ctx) == 0)
                    {
                        if (_buf != 0) cuMemFree(_buf);
                        IntPtr d; cuCtxPopCurrent(out d);
                    }
                    cuCtxDestroy(_ctx);
                }
            }
            catch { }
            _ctx = IntPtr.Zero;
        }
    }
}
