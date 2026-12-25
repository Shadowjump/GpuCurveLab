// Stock-only hardware check of the CudaLoad / VramTest / load-pause changes (2026-12-16). Never touches the curve or
// offsets. Compile with src, /main:GpuLab.HwCheck.
using System;
using System.Reflection;
using System.Threading;

namespace GpuLab
{
    internal static class HwCheck
    {
        private static int Main(string[] a)
        {
            if (a.Length >= 2 && a[0] == HelperLink.Arg) return CudaHelper.Run(a[1]);
            const BindingFlags P = BindingFlags.NonPublic | BindingFlags.Instance;
            var nv = new Nvml();
            int fails = 0;

            // --- CUDA check load
            var c = new CudaWorker();
            if (!c.Open() || !c.Prepare()) { Console.WriteLine("CUDA open/prepare FAILED: " + (c.Error ?? c.LastCudaError)); return 1; }
            Console.WriteLine("CUDA prepare OK, iters = " + typeof(CudaWorker).GetField("_iters", P).GetValue(c));
            c.Duty = 0.2; c.Start(); Thread.Sleep(6000);
            Console.WriteLine("duty 0.2, 6 s: launches " + c.Launches + ", mismatches " + c.Mismatches + ", err " + c.LastCudaError);
            if (c.Mismatches != 0 || c.LastCudaError != null) fails++;
            c.Duty = 1.0; Thread.Sleep(4000);
            Console.WriteLine("duty 1.0: launches " + c.Launches + ", mismatches " + c.Mismatches + ", " + nv.Read().PowerW + " W");
            if (c.Mismatches != 0) fails++;
            c.Dispose();

            // --- VRAM test
            var v = new VramWorker();
            if (!v.Open(0.5)) { Console.WriteLine("VRAM open FAILED: " + v.Error); return 1; }
            Console.WriteLine("VRAM: " + (v.Bytes >> 20) + " MB under test");
            var sw = System.Diagnostics.Stopwatch.StartNew(); int passes = 0; double g = 0; long bad = 0;
            while (sw.Elapsed.TotalSeconds < 6) { double x; long b = v.Pass(out x); bad += b; g = x; passes++; }
            Console.WriteLine(string.Format("{0} passes in 6 s, bad {1}, last {2:F1} GB/s", passes, bad, g));
            if (bad != 0) fails++;
            // the copy check must count every piece when the expected pattern is wrong (seed + 1000)
            var ctx = (IntPtr)typeof(VramWorker).GetField("_ctx", P).GetValue(v);
            ulong buf = (ulong)typeof(VramWorker).GetField("_buf", P).GetValue(v), n4 = (ulong)typeof(VramWorker).GetField("_n4", P).GetValue(v);
            uint seed = (uint)typeof(VramWorker).GetField("_seed", P).GetValue(v) - 1;
            var check = typeof(VramWorker).GetField("_check", P).GetValue(v);
            var launch = typeof(VramWorker).GetMethod("Launch", P);
            var t = typeof(VramWorker);
            Func<string, MethodInfo> ext = n => t.GetMethod(n, BindingFlags.NonPublic | BindingFlags.Static);
            ext("cuCtxPushCurrent").Invoke(null, new object[] { ctx });
            ulong err = (ulong)t.GetField("_err", P).GetValue(v);
            ext("cuMemsetD32").Invoke(null, new object[] { err, 0u, (UIntPtr)1 });
            ulong half = (n4 / 2) * 16;
            launch.Invoke(v, new object[] { check, buf + half, n4 / 2, seed, true });     // right seed: expect 0
            ext("cuCtxSynchronize").Invoke(null, null);
            var host = new uint[1]; ext("cuMemcpyDtoH").Invoke(null, new object[] { host, err, (UIntPtr)4 });
            Console.WriteLine("copied half, right seed: " + host[0] + " bad (want 0)");
            if (host[0] != 0) fails++;
            ext("cuMemsetD32").Invoke(null, new object[] { err, 0u, (UIntPtr)1 });
            launch.Invoke(v, new object[] { check, buf + half, n4 / 2, seed + 1000, true }); // wrong seed: expect all
            ext("cuCtxSynchronize").Invoke(null, null);
            ext("cuMemcpyDtoH").Invoke(null, new object[] { host, err, (UIntPtr)4 });
            Console.WriteLine("copied half, wrong seed: " + host[0] + " bad (want " + (n4 / 2) + ")");
            if (host[0] != n4 / 2) fails++;
            object[] pa = { IntPtr.Zero }; ext("cuCtxPopCurrent").Invoke(null, pa);
            v.Dispose();

            // --- 3D load: intensity 0 must stop drawing, and it must come back; every kind of load must draw
            {
                var gl = new GlLoad("HwCheck", true); if (gl.Error != null || gl.Fallback) { Console.WriteLine("BAD: the film did not start: " + gl.Error + GlLoad.SceneError); fails++; }
                Func<string, bool> moves = n => { Thread.Sleep(500); long f = gl.Frames; Thread.Sleep(4000); bool ok = gl.Frames > f; Console.WriteLine(string.Format("{0}: {1:F0} frames a second, {2:F0} W {3}", n, (gl.Frames - f) / 4.0, nv.Read().PowerW, gl.Error)); return ok; };
                gl.Intensity = 1; if (!moves("film")) fails++; gl.Extra = 1; if (!moves("film + extra")) fails++; gl.Light = true; if (!moves("light")) fails++; gl.Light = false; gl.Extra = 0;
                gl.Intensity = 0; Thread.Sleep(1500); if (moves("paused (must be 0)")) fails++; gl.Intensity = 0.15; if (!moves("0.15")) fails++; gl.Intensity = 1; if (!moves("back to full")) fails++;
                gl.Close(); if (!gl.Closed || gl.ClosedByUser) { Console.WriteLine("BAD: close"); fails++; }
            }
            Console.WriteLine(fails == 0 ? "ALL OK" : fails + " FAILED");
            return fails;
        }
    }
}
