// Hardware check of the CUDA helper process (HelperLink / CudaHelper, 2026-12-21, issue 5): a real CUDA error 700 in one
// helper, then a new helper must work. Stock only: never touches the curve, clocks or offsets. The 700 is made on purpose
// by a kernel that writes to a bad address (no driver reset, no effect outside its own process).
// Build: csc /platform:x64 /out:HelperCheck.exe /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
//        /r:System.Web.Extensions.dll /main:GpuLab.HelperCheck src\*.cs tests\HelperCheck.cs
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GpuLab
{
    internal static class HelperCheck
    {
        [DllImport("nvcuda.dll")] private static extern int cuInit(uint f);
        [DllImport("nvcuda.dll")] private static extern int cuDeviceGet(out int d, int o);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxCreate_v2")] private static extern int cuCtxCreate(out IntPtr c, uint f, int d);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxPopCurrent_v2")] private static extern int cuCtxPopCurrent(out IntPtr c);
        [DllImport("nvcuda.dll", EntryPoint = "cuCtxPushCurrent_v2")] private static extern int cuCtxPushCurrent(IntPtr c);
        [DllImport("nvcuda.dll")] private static extern int cuModuleLoadData(out IntPtr m, byte[] img);
        [DllImport("nvcuda.dll")] private static extern int cuModuleGetFunction(out IntPtr f, IntPtr m, string n);
        [DllImport("nvcuda.dll")] private static extern int cuLaunchKernel(IntPtr f, uint a, uint b, uint c, uint d, uint e, uint g, uint sh, IntPtr st, IntPtr[] args, IntPtr ex);
        [DllImport("nvcuda.dll")] private static extern int cuCtxSynchronize();

        private const string Env = "GPULAB_HELPERCHECK_FAULT";   // "early": 700 before the helper starts; "late": 2 s after; "wrong": a made-up wrong result every 3 s

        /// <summary>A kernel that stores to address 16: error 700, and CUDA is done for this process.</summary>
        private static int Fault()
        {
            int dev; IntPtr ctx, mod, fn;
            cuInit(0); cuDeviceGet(out dev, 0);
            if (cuCtxCreate(out ctx, 0, dev) != 0) return -1;
            const string ptx = ".version 7.0\n.target sm_52\n.address_size 64\n.visible .entry bad()\n{\n .reg .b64 %rd<2>;\n .reg .b32 %r<2>;\n mov.u64 %rd1, 16;\n mov.u32 %r1, 7;\n st.global.u32 [%rd1], %r1;\n ret;\n}\n";
            cuModuleLoadData(out mod, Encoding.ASCII.GetBytes(ptx + "\0"));
            cuModuleGetFunction(out fn, mod, "bad");
            cuLaunchKernel(fn, 1, 1, 1, 1, 1, 1, 0, IntPtr.Zero, new IntPtr[0], IntPtr.Zero);
            int e = cuCtxSynchronize();
            IntPtr d; cuCtxPopCurrent(out d);
            return e;
        }

        private static int Main(string[] a)
        {
            if (a.Length >= 2 && a[0] == HelperLink.Arg)
            {
                string f = Environment.GetEnvironmentVariable(Env);
                if (f == "early") Fault();
                if (f == "late") new Thread(() => { Thread.Sleep(2000); Fault(); }) { IsBackground = true }.Start();
                if (f == "wrong") new Thread(() => { while (true) { Thread.Sleep(3000); if (CudaHelper.CoreWorker != null) Interlocked.Increment(ref CudaHelper.CoreWorker.Mismatches); } }) { IsBackground = true }.Start();
                return CudaHelper.Run(a[1]);
            }
            int fails = 0;
            Action<bool, string> check = (ok, what) => { Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what); if (!ok) fails++; };
            Func<int> helpers = () => Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName).Length - 1;

            Console.WriteLine("0. core: a wrong result, cleared for the next step (issue 5, 0.3.12)");
            Environment.SetEnvironmentVariable(Env, "wrong");
            var m = new CudaLoad();
            check(m.Open() && m.Prepare(), "open + prepare (" + (m.Error ?? m.LastCudaError ?? m.DeviceName) + ")");
            m.Duty = 0.2; m.Start(); m.ClearMismatches();
            for (int round = 1; round <= 2; round++)
            {
                var w0 = Stopwatch.StartNew();
                while (Interlocked.Read(ref m.Mismatches) == 0 && w0.Elapsed.TotalSeconds < 6) Thread.Sleep(10);
                check(Interlocked.Read(ref m.Mismatches) == 1, "round " + round + ": the wrong result is seen (" + Interlocked.Read(ref m.Mismatches) + ")");
                m.ClearMismatches();
                long seen = Interlocked.Read(ref m.Mismatches), l = Interlocked.Read(ref m.Launches);
                for (int i = 0; i < 100; i++) { Thread.Sleep(15); seen = Math.Max(seen, Interlocked.Read(ref m.Mismatches)); }
                check(seen == 0 && Interlocked.Read(ref m.Launches) > l, "round " + round + ": cleared, and stays 0 while the load runs (" + seen + ", " + (Interlocked.Read(ref m.Launches) - l) + " launches)");
            }
            m.Dispose(); Thread.Sleep(300);
            if (a.Length > 0 && a[0] == "clear") { Console.WriteLine(fails == 0 ? "ALL OK" : "FAILED " + fails); return fails; }

            Console.WriteLine("1. core: 700 while the load runs");
            Environment.SetEnvironmentVariable(Env, "late");
            var c = new CudaLoad();
            check(c.Open() && c.Prepare(), "open + prepare (" + (c.Error ?? c.LastCudaError ?? c.DeviceName) + ")");
            c.Duty = 0.2; c.Start();
            var sw = Stopwatch.StartNew();
            while (c.LastCudaError == null && sw.Elapsed.TotalSeconds < 15) Thread.Sleep(50);
            check(c.LastCudaError != null && c.LastCudaError.Contains("700"), "the load reports it: " + c.LastCudaError + " after " + Interlocked.Read(ref c.Launches) + " launches");
            check(!c.Running, "load not running");
            c.Dispose(); Thread.Sleep(300);
            check(helpers() == 0, "helper gone after Dispose");

            Console.WriteLine("2. core: helper whose CUDA is already broken (the reporter's state)");
            Environment.SetEnvironmentVariable(Env, "early");
            c = new CudaLoad();
            bool opened = c.Open();
            check(!opened && (c.Error ?? "").Contains("700"), "open fails: " + c.Error);
            c.Dispose();

            Console.WriteLine("3. core: the next helper works (no restart of the lab, no reboot)");
            Environment.SetEnvironmentVariable(Env, null);
            c = new CudaLoad();
            check(c.Open() && c.Prepare(), "open + prepare (" + (c.Error ?? c.LastCudaError ?? c.DeviceName) + ")");
            c.Duty = 0.2; c.Start();
            long l0 = Interlocked.Read(ref c.Launches); Thread.Sleep(3000);
            long l1 = Interlocked.Read(ref c.Launches);
            check(l1 > l0 + 5 && c.LastCudaError == null && Interlocked.Read(ref c.Mismatches) == 0 && c.Running, "runs: " + (l1 - l0) + " launches in 3 s, 0 mismatches, no error");
            c.Paused = true; Thread.Sleep(500); l0 = Interlocked.Read(ref c.Launches); Thread.Sleep(1000);
            check(Interlocked.Read(ref c.Launches) == l0, "pause stops launches");
            c.Paused = false; Thread.Sleep(1000);
            check(Interlocked.Read(ref c.Launches) > l0, "unpause resumes");
            check(c.Stop(), "stop");
            c.Dispose(); Thread.Sleep(300);
            check(helpers() == 0, "helper gone after Dispose");

            Console.WriteLine("4. vram: 700 during passes, then a new helper");
            Environment.SetEnvironmentVariable(Env, "late");
            var v = new VramTest();
            check(v.Open(0.3), "open: " + (v.Error ?? (v.Bytes >> 20) + " of " + (v.TotalBytes >> 20) + " MB"));
            string err = null; int passes = 0; sw.Restart();
            while (err == null && sw.Elapsed.TotalSeconds < 15) { try { double g; v.Pass(out g); passes++; } catch (Exception ex) { err = ex.Message; } }
            check(err != null && err.Contains("700"), "pass throws after " + passes + " passes: " + err);
            v.Dispose();
            Environment.SetEnvironmentVariable(Env, null);
            v = new VramTest();
            check(v.Open(0.3), "new helper opens: " + (v.Error ?? (v.Bytes >> 20) + " MB"));
            double gb; long bad = v.Pass(out gb);
            check(bad == 0 && gb > 0, "pass: " + bad + " wrong, " + gb.ToString("0") + " GB/s");
            bool ran = false;
            bad = v.Hold(() => { ran = true; Thread.Sleep(500); });
            check(ran && bad == 0, "hold: 'between' ran in the lab, " + bad + " wrong");
            v.Dispose(); Thread.Sleep(300);
            check(helpers() == 0, "helper gone after Dispose");

            Console.WriteLine("5. the lab ends without Dispose: its helper ends too");
            var p = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--orphan") { UseShellExecute = false });
            p.WaitForExit(30000);
            Thread.Sleep(1500);
            check(helpers() == 0, "no helper left over");

            Console.WriteLine(fails == 0 ? "ALL OK" : fails + " FAILED");
            return fails == 0 ? 0 : 1;
        }

        // used by step 5: start a helper, then end this process the hard way
        static HelperCheck()
        {
            string[] a = Environment.GetCommandLineArgs();
            if (a.Length > 1 && a[1] == "--orphan")
            {
                var c = new CudaLoad();
                c.Open(); c.Prepare(); c.Start();
                Thread.Sleep(1000);
                Process.GetCurrentProcess().Kill();
            }
        }
    }
}
