using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GpuLab
{
    /// <summary>
    /// GpuCurveLab.exe --cuda-helper core|vram: the helper process the lab starts for its CUDA work (see HelperLink for
    /// why). No window. Reads one command per line on stdin, answers "r ..." on stdout; ends on "quit" or when the lab's
    /// end of the pipe closes (the lab ended, or was ended).
    /// core: open, prepare, start, stop, reset, clear, duty x, pause 0|1; sends "s launches mismatches running error" every 50 ms
    ///       while something changes, and before every answer.
    /// vram: open share, pass, hold (answers "between", waits for "go").
    /// </summary>
    internal static class CudaHelper
    {
        private static readonly object Out = new object();
        private static StreamWriter _out;
        private static StreamReader _in;
        internal static CudaWorker CoreWorker;   // for tests\HelperCheck.cs only

        public static int Run(string kind)
        {
            try
            {
                _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                _in = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                if (kind == "core") Core();
                else if (kind == "vram") Vram();
                else return 2;
                return 0;
            }
            catch { return 1; }
        }

        private static void Write(string line) { lock (Out) _out.WriteLine(line); }

        private static string OneLine(string s) { return s == null ? "" : s.Replace('\r', ' ').Replace('\n', ' '); }

        // ----- core: CudaWorker -----

        private static void Core()
        {
            var w = CoreWorker = new CudaWorker();
            bool done = false;
            string last = null;
            Func<string> state = () => string.Format(CultureInfo.InvariantCulture, "s {0} {1} {2} {3}",
                Interlocked.Read(ref w.Launches), Interlocked.Read(ref w.Mismatches), w.Running ? "1" : "0", OneLine(w.LastCudaError)).TrimEnd();
            var status = new Thread(() =>
            {
                while (!done)
                {
                    lock (Out)
                    {
                        string s = state();
                        if (s != last) { _out.WriteLine(s); last = s; }
                    }
                    Thread.Sleep(50);
                }
            }) { IsBackground = true, Name = "status" };
            status.Start();
            Action<string> answer = r => { lock (Out) { string s = state(); _out.WriteLine(s); last = s; _out.WriteLine("r " + r); } };
            try
            {
                string line;
                while ((line = _in.ReadLine()) != null)
                {
                    string[] a = line.Split(' ');
                    switch (a[0])
                    {
                        case "open": answer(w.Open() ? "ok " + OneLine(w.DeviceName) : "err " + OneLine(w.Error)); break;
                        case "prepare": answer(w.Prepare() ? "ok" : "err " + OneLine(w.LastCudaError)); break;
                        case "start": w.Start(); answer("ok"); break;
                        case "stop": answer(w.Stop() ? "1" : "0"); break;
                        case "reset": w.ResetReference(); answer("ok"); break;
                        case "clear": Interlocked.Exchange(ref w.Mismatches, 0); answer("ok"); break;
                        case "duty": { double d; if (a.Length > 1 && double.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out d)) w.Duty = d; break; }
                        case "pause": w.Paused = a.Length > 1 && a[1] == "1"; break;
                        case "quit": return;
                    }
                }
            }
            finally
            {
                done = true;
                w.Dispose();   // waits up to 3 s for a worker inside the driver; the lab stops this process if it takes longer
            }
        }

        // ----- vram: VramWorker -----

        private static void Vram()
        {
            var w = new VramWorker();
            try
            {
                string line;
                while ((line = _in.ReadLine()) != null)
                {
                    string[] a = line.Split(' ');
                    try
                    {
                        switch (a[0])
                        {
                            case "open":
                                {
                                    double share;
                                    if (a.Length < 2 || !double.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out share)) { Write("r err bad open"); break; }
                                    Write(w.Open(share) ? string.Format(CultureInfo.InvariantCulture, "r ok {0} {1}", w.Bytes, w.TotalBytes) : "r err " + OneLine(w.Error));
                                    break;
                                }
                            case "pass":
                                {
                                    double g;
                                    long bad = w.Pass(out g);
                                    Write(string.Format(CultureInfo.InvariantCulture, "r ok {0} {1:R}", bad, g));
                                    break;
                                }
                            case "hold":
                                {
                                    long bad = w.Hold(() =>
                                    {
                                        // the lab switches the clocks now; it says "go" when they are back
                                        Write("r between");
                                        string go;
                                        while ((go = _in.ReadLine()) != null && go != "go")
                                            if (go == "quit") throw new OperationCanceledException();
                                        if (go == null) throw new OperationCanceledException();
                                    });
                                    Write("r ok " + bad.ToString(CultureInfo.InvariantCulture));
                                    break;
                                }
                            case "go": Write("r ex go without hold"); break;
                            case "quit": return;
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { Write("r ex " + OneLine(ex.Message)); }
                }
            }
            finally { w.Dispose(); }
        }
    }
}
