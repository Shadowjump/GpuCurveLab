using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GpuLab
{
    /// <summary>
    /// Video-memory test through the CUDA driver API (no toolkit: the driver compiles the PTX). Takes most of the free
    /// VRAM, and each pass writes a pattern that depends on every word's address and the pass number, then reads all of it
    /// back and counts the words that came back wrong. Every pass also gives the memory bandwidth (GB/s).
    ///
    /// Why both: too high a memory clock first shows as wrong data (the "artifacts before the freeze"), and on GDDR6X /
    /// GDDR7 also as lost speed: the memory notices the bad transfers and repeats them, so bandwidth stops rising, then
    /// drops, before anything visibly breaks. The core load (CudaLoad) works on 2 MB, which lives in the GPU's cache and
    /// never reaches the memory chips: it can't see any of this.
    /// Runs in the CUDA helper process (CudaHelper), never in the lab itself: the lab uses VramTest (see HelperLink).
    /// </summary>
    internal sealed class VramWorker : IDisposable
    {
        [DllImport("nvcuda.dll")] private static extern int cuInit(uint flags);
        [DllImport("nvcuda.dll")] private static extern int cuDeviceGet(out int dev, int ordinal);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxCreate_v2")] private static extern int cuCtxCreate(out IntPtr ctx, uint flags, int dev);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxDestroy_v2")] private static extern int cuCtxDestroy(IntPtr ctx);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxPushCurrent_v2")] private static extern int cuCtxPushCurrent(IntPtr ctx);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxPopCurrent_v2")] private static extern int cuCtxPopCurrent(out IntPtr ctx);
        [DllImport("nvcuda.dll")] private static extern int cuCtxSynchronize();
        [DllImport("nvcuda.dll")] private static extern int cuModuleLoadData(out IntPtr mod, byte[] image);
        [DllImport("nvcuda.dll")] private static extern int cuModuleGetFunction(out IntPtr fn, IntPtr mod, string name);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemGetInfo_v2")] private static extern int cuMemGetInfo(out UIntPtr free, out UIntPtr total);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemAlloc_v2")] private static extern int cuMemAlloc(out ulong dptr, UIntPtr size);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemFree_v2")] private static extern int cuMemFree(ulong dptr);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemcpyDtoH_v2")] private static extern int cuMemcpyDtoH(uint[] dst, ulong src, UIntPtr size);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemcpyDtoD_v2")] private static extern int cuMemcpyDtoD(ulong dst, ulong src, UIntPtr size);
        [DllImport("nvcuda.dll", EntryPoint = "cuMemsetD32_v2")] private static extern int cuMemsetD32(ulong dptr, uint value, UIntPtr n);
        [DllImport("nvcuda.dll")] private static extern int cuLaunchKernel(IntPtr f, uint gx, uint gy, uint gz, uint bx, uint by, uint bz,
                                                                            uint shared, IntPtr stream, IntPtr[] args, IntPtr extra);

        private const uint Blocks = 4096, Threads = 256;

        // Both kernels walk the buffer in 16-byte pieces (v4 loads/stores, full speed), grid-stride. The value of word w in
        // pass s is a hash of (w, s): every bit flips across passes, and a word read from the wrong place is caught too.
        private const string Hash = @"
 mul.lo.u32 %h, %w, 0x9E3779B1;
 xor.b32 %h, %h, %wh;
 xor.b32 %h, %h, %s;
 shr.u32 %t, %h, 15; xor.b32 %h, %h, %t; mul.lo.u32 %h, %h, 0x2C1B3C6D;
 shr.u32 %t, %h, 12; xor.b32 %h, %h, %t; mul.lo.u32 %h, %h, 0x297A2D39;
 shr.u32 %t, %h, 15; xor.b32 %h, %h, %t;";

        private static string Kernel(string name, bool check)
        {
            var sb = new StringBuilder();
            sb.Append(".visible .entry " + name + "(.param .u64 bufp, .param .u64 n4p, .param .u32 seedp" + (check ? ", .param .u64 errp" : "") + ")\n{\n");
            sb.Append(" .reg .pred %p, %bad;\n .reg .b32 %r<8>, %v<4>, %x<4>, %s, %w, %wh, %h, %t;\n .reg .b64 %rd<12>;\n");
            sb.Append(" ld.param.u64 %rd1, [bufp]; cvta.to.global.u64 %rd1, %rd1;\n ld.param.u64 %rd2, [n4p];\n ld.param.u32 %s, [seedp];\n");
            if (check) sb.Append(" ld.param.u64 %rd9, [errp]; cvta.to.global.u64 %rd9, %rd9;\n");
            sb.Append(" mov.u32 %r1, %ctaid.x; mov.u32 %r2, %ntid.x; mov.u32 %r3, %tid.x; mov.u32 %r4, %nctaid.x;\n");
            sb.Append(" mul.wide.u32 %rd3, %r1, %r2; cvt.u64.u32 %rd4, %r3; add.u64 %rd3, %rd3, %rd4;\n");   // i (16-byte piece)
            sb.Append(" mul.wide.u32 %rd5, %r4, %r2;\n");                                                    // stride
            if (check) sb.Append(" mov.u32 %r6, 0;\n");                                                  // this thread's bad pieces
            sb.Append(" setp.ge.u64 %p, %rd3, %rd2; @%p bra DONE;\nLOOP:\n");
            sb.Append(" shl.b64 %rd6, %rd3, 4; add.u64 %rd7, %rd1, %rd6;\n");                                // address
            sb.Append(" shl.b64 %rd8, %rd3, 2; shr.u64 %rd10, %rd8, 32; cvt.u32.u64 %wh, %rd10;\n");         // word index hi
            if (check) sb.Append(" ld.global.v4.u32 {%v0, %v1, %v2, %v3}, [%rd7];\n");
            for (int k = 0; k < 4; k++)
            {
                sb.Append(" cvt.u32.u64 %w, %rd8; add.u32 %w, %w, " + k + ";" + Hash + "\n mov.b32 %x" + k + ", %h;\n");
            }
            if (check)
            {
                sb.Append(" setp.ne.u32 %bad, %v0, %x0;\n");
                for (int k = 1; k < 4; k++) sb.Append(" setp.ne.or.u32 %bad, %v" + k + ", %x" + k + ", %bad;\n");
                sb.Append(" @%bad add.u32 %r6, %r6, 1;\n");
            }
            else sb.Append(" st.global.v4.u32 [%rd7], {%x0, %x1, %x2, %x3};\n");
            sb.Append(" add.u64 %rd3, %rd3, %rd5; setp.lt.u64 %p, %rd3, %rd2; @%p bra LOOP;\nDONE:\n");
            // one atomic per thread at the end, not one per bad piece: a clock that fails everywhere must not stall the
            // kernel on millions of atomics to one address (a slow pass risks a driver reset instead of a clean FAIL)
            if (check) sb.Append(" setp.ne.u32 %bad, %r6, 0;\n @%bad atom.global.add.u32 %r5, [%rd9], %r6;\n");
            sb.Append(" ret;\n}\n");
            return sb.ToString();
        }

        private static string Ptx { get { return ".version 7.0\n.target sm_52\n.address_size 64\n" + Kernel("vfill", false) + Kernel("vcheck", true); } }

        private IntPtr _ctx, _mod, _fill, _check;
        private ulong _buf, _err;
        private ulong _n4;
        private uint _seed = 1;
        private readonly uint[] _errHost = new uint[1];

        public string Error { get; private set; }
        /// <summary>Bytes under test (most of the free VRAM).</summary>
        public long Bytes { get { return (long)_n4 * 16; } }
        public long TotalBytes { get; private set; }

        /// <param name="share">how much of the free VRAM to take (the rest stays for Windows and the screen)</param>
        public bool Open(double share)
        {
            try
            {
                int dev, e;
                if ((e = cuInit(0)) != 0) { Error = "cuInit " + e; return false; }
                if ((e = cuDeviceGet(out dev, 0)) != 0) { Error = "no CUDA device (" + e + ")"; return false; }
                if ((e = cuCtxCreate(out _ctx, 0, dev)) != 0) { Error = "cuCtxCreate " + e; return false; }
                try
                {
                    if ((e = cuModuleLoadData(out _mod, Encoding.ASCII.GetBytes(Ptx + "\0"))) != 0) { Error = "PTX load " + e; return false; }
                    if ((e = cuModuleGetFunction(out _fill, _mod, "vfill")) != 0 || (e = cuModuleGetFunction(out _check, _mod, "vcheck")) != 0) { Error = "no kernel " + e; return false; }
                    UIntPtr free, total;
                    if ((e = cuMemGetInfo(out free, out total)) != 0) { Error = "cuMemGetInfo " + e; return false; }
                    TotalBytes = (long)total.ToUInt64();
                    // leave at least 768 MB free; ask for less until the driver says yes
                    long want = Math.Min((long)(free.ToUInt64() * share), (long)free.ToUInt64() - (768L << 20));
                    want &= ~((64L << 20) - 1);
                    while (want >= (256L << 20) && cuMemAlloc(out _buf, (UIntPtr)(ulong)want) != 0) want -= 256L << 20;
                    if (want < (256L << 20)) { Error = "not enough free video memory"; return false; }
                    _n4 = (ulong)want / 16;
                    if ((e = cuMemAlloc(out _err, (UIntPtr)4)) != 0) { Error = "cuMemAlloc " + e; return false; }
                    return true;
                }
                finally { IntPtr d; cuCtxPopCurrent(out d); }
            }
            catch (DllNotFoundException) { Error = "nvcuda.dll not found"; return false; }
        }

        /// <summary>
        /// One pass: write the whole buffer, read it all back, then copy one half onto the other and check the copy (the
        /// copy runs the memory at full read + write speed; until 0.3.2 its result was never checked). Returns the number
        /// of 16-byte pieces that came back wrong. gbps = the copy's speed (bytes read + written per second): a plain copy is
        /// limited by the memory, not by the core clock (the pattern check is: ~370 GB/s at a 1500 MHz core, ~580 at
        /// 2700 on a 5070 Ti laptop, while +400 MHz memory moved it 0.3 %). Throws on a CUDA / driver error.
        /// </summary>
        public long Pass(out double gbps)
        {
            int e = cuCtxPushCurrent(_ctx);
            if (e != 0) throw new InvalidOperationException("CUDA context " + e);
            try
            {
                uint seed = _seed++;
                if ((e = cuMemsetD32(_err, 0, (UIntPtr)1)) != 0) throw new InvalidOperationException("CUDA error " + e);
                Launch(_fill, _buf, _n4, seed, false);
                Launch(_check, _buf, _n4, seed, true);
                if ((e = cuCtxSynchronize()) != 0) throw new InvalidOperationException("CUDA error " + e);
                // speed: copy the first half onto the second (the next pass writes it all again)
                ulong half = (_n4 / 2) * 16;
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 2; i++)
                    if ((e = cuMemcpyDtoD(_buf + half, _buf, (UIntPtr)half)) != 0) throw new InvalidOperationException("CUDA copy error " + e);
                if ((e = cuCtxSynchronize()) != 0) throw new InvalidOperationException("CUDA error " + e);
                double s = sw.Elapsed.TotalSeconds;
                gbps = s > 0 ? half * 2.0 * 2 / s / 1e9 : 0;
                // the second half now holds the first half's pattern; the hash is by position from the start of the
                // checked range, so checking it from its own start with the same seed expects exactly that (not timed)
                Launch(_check, _buf + half, _n4 / 2, seed, true);
                if ((e = cuCtxSynchronize()) != 0) throw new InvalidOperationException("CUDA error " + e);
                if ((e = cuMemcpyDtoH(_errHost, _err, (UIntPtr)4)) != 0) throw new InvalidOperationException("CUDA copy error " + e);
                return _errHost[0];
            }
            finally { IntPtr d; cuCtxPopCurrent(out d); }
        }

        /// <summary>Writes the whole buffer, runs 'between' (the memory scan switches the memory clock down and up there),
        /// then reads it all back: data written at one clock must survive the switch. Returns the wrong 16-byte pieces;
        /// throws like Pass.</summary>
        public long Hold(Action between)
        {
            int e = cuCtxPushCurrent(_ctx);
            if (e != 0) throw new InvalidOperationException("CUDA context " + e);
            try
            {
                uint seed = _seed++;
                if ((e = cuMemsetD32(_err, 0, (UIntPtr)1)) != 0) throw new InvalidOperationException("CUDA error " + e);
                Launch(_fill, _buf, _n4, seed, false);
                if ((e = cuCtxSynchronize()) != 0) throw new InvalidOperationException("CUDA error " + e);
                between();
                Launch(_check, _buf, _n4, seed, true);
                if ((e = cuCtxSynchronize()) != 0) throw new InvalidOperationException("CUDA error " + e);
                if ((e = cuMemcpyDtoH(_errHost, _err, (UIntPtr)4)) != 0) throw new InvalidOperationException("CUDA copy error " + e);
                return _errHost[0];
            }
            finally { IntPtr d; cuCtxPopCurrent(out d); }
        }

        private void Launch(IntPtr fn, ulong buf, ulong n4, uint seed, bool check)
        {
            ulong err = _err;
            GCHandle hb = GCHandle.Alloc(buf, GCHandleType.Pinned), hn = GCHandle.Alloc(n4, GCHandleType.Pinned),
                     hs = GCHandle.Alloc(seed, GCHandleType.Pinned), he = GCHandle.Alloc(err, GCHandleType.Pinned);
            try
            {
                IntPtr[] args = check ? new[] { hb.AddrOfPinnedObject(), hn.AddrOfPinnedObject(), hs.AddrOfPinnedObject(), he.AddrOfPinnedObject() }
                                      : new[] { hb.AddrOfPinnedObject(), hn.AddrOfPinnedObject(), hs.AddrOfPinnedObject() };
                int e = cuLaunchKernel(fn, Blocks, 1, 1, Threads, 1, 1, 0, IntPtr.Zero, args, IntPtr.Zero);
                if (e != 0) throw new InvalidOperationException("CUDA error " + e);
            }
            finally { hb.Free(); hn.Free(); hs.Free(); he.Free(); }
        }

        public void Dispose()
        {
            try
            {
                if (_ctx != IntPtr.Zero)
                {
                    cuCtxPushCurrent(_ctx);
                    if (_buf != 0) cuMemFree(_buf);
                    if (_err != 0) cuMemFree(_err);
                    IntPtr d; cuCtxPopCurrent(out d);
                    cuCtxDestroy(_ctx);
                }
            }
            catch { }
            _ctx = IntPtr.Zero; _buf = _err = 0;
        }
    }
}
