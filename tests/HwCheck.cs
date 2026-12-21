// Stock-only hardware check of the CudaLoad / VramTest / load-pause changes (2026-12-16). Never touches the curve or
// offsets; flat-load.txt (the flat load's tuned passes) is saved first and put back. Compile with src, /main:GpuLab.HwCheck.
using System;
using System.Reflection;
using System.Threading;

namespace GpuLab
{
    internal static class HwCheck
    {
        private static int Main(string[] a)
        {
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

            // --- 3D load: intensity 0 must stop drawing; full -> 0 -> full must not upset the flat load's tuned passes
            string pf = System.IO.Path.Combine(LabPaths.Dir, "flat-load.txt");
            byte[] saved = System.IO.File.Exists(pf) ? System.IO.File.ReadAllBytes(pf) : null;
            try
            {
                var gl = new GlLoad("HwCheck"); gl.Intensity = 1.0; Thread.Sleep(5000);
                var form = typeof(GlLoad).GetProperty("Lf", P).GetValue(gl, null);
                PropertyInfo pp = form.GetType().GetProperty("Passes");
                Func<string> tuned = () => pp == null ? "n/a" : pp.GetValue(form, null).ToString();
                long f0 = gl.Frames; double w1 = nv.Read().PowerW; string p0 = tuned();
                gl.Intensity = 0; Thread.Sleep(1500); long f1 = gl.Frames; Thread.Sleep(5000); long f2 = gl.Frames; double w0 = nv.Read().PowerW;
                Console.WriteLine(string.Format("3D ({0}): frames full {1}, frames during 5 s at 0: {2}; {3:F0} W full -> {4:F0} W paused; err {5}",
                    GlLoad.UseFlat ? "flat" : "donut", f0, f2 - f1, w1, w0, gl.Error));
                if (f2 != f1) fails++;
                gl.Intensity = 1.0; Thread.Sleep(5000); long f3 = gl.Frames; double w2 = nv.Read().PowerW;
                Console.WriteLine(string.Format("back to full: frames moving {0}, {1:F0} W, passes {2} -> {3}", f3 > f2, w2, p0, tuned()));
                if (f3 <= f2) fails++;
                gl.Intensity = 0.35; Thread.Sleep(2000); long f4 = gl.Frames;
                Console.WriteLine("0.35: frames moving " + (f4 > f3));
                if (f4 <= f3) fails++;
                gl.Close();
            }
            finally
            {
                if (saved != null) System.IO.File.WriteAllBytes(pf, saved);
                else if (System.IO.File.Exists(pf)) System.IO.File.Delete(pf);
            }
            Console.WriteLine(fails == 0 ? "ALL OK" : fails + " FAILED");
            return fails;
        }
    }
}
