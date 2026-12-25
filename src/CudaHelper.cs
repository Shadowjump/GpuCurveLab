using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GpuLab
{
    /// <summary>
    /// GpuCurveLab.exe --cuda-helper core|vram|gl: the helper process the lab starts for its CUDA work and its 3D load (see HelperLink and
    /// GlLoad for why). No window but the 3D one. Reads one command per line on stdin, answers "r ..." on stdout; ends on "quit" or when the lab's
    /// end of the pipe closes (the lab ended, or was ended).
    /// core: open, prepare, start, stop, reset, clear, duty x, pause 0|1, guard (lab gone without "quit" = curve to stock); sends "s launches mismatches running error" every 50 ms
    ///       while something changes, and before every answer.
    /// gl: open heavy flat title, set intensity extra light, check, note word; sends "w frames pictures wrong closed crashed fallback renderer error scene-error".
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
                else if (kind == "gl") Window3D();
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
            bool done = false, guard = false, quit = false;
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
                        case "guard": guard = true; break;
                        case "quit": quit = true; return;
                    }
                }
            }
            finally
            {
                done = true;
                // The lab died during a scan (a driver crash can end it): the clock under test would stay on the GPU. The driver may need some seconds.
                if (guard && !quit) for (int i = 0; i < 20 && !NvCurve.ResetToStock(); i++) Thread.Sleep(1000);
                w.Dispose();   // waits up to 3 s for a worker inside the driver; the lab stops this process if it takes longer
            }
        }

        // ----- gl: the 3D load window (GlWindow) -----

        internal static string Pack(string s) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s)); }
        internal static string Unpack(string s) { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }

        private static void Window3D()
        {
            GlWindow w = null; string last = null;
            Func<string, string> word = t => string.IsNullOrEmpty(t) ? "-" : Pack(t);
            Action tell = () =>
            {
                lock (Out)
                {
                    string s = string.Format(CultureInfo.InvariantCulture, "w {0} {1} {2} {3} {4} {5} {6} {7} {8}", w.Frames, w.Pictures, w.WrongPictures, w.Closed ? 1 : 0, w.Crashed ? 1 : 0, w.Fallback ? 1 : 0,
                        word(w.Renderer), word(w.Error), word(GlLoad.SceneError));
                    if (s != last) { _out.WriteLine(s); last = s; }
                }
            };
            string line;
            while ((line = _in.ReadLine()) != null)
            {
                string[] a = line.Split(' ');
                if (a[0] == "quit") break;
                if (a[0] == "open" && w == null)
                {
                    w = new GlWindow(Unpack(a[3]), a[1] == "1", a[2] == "1"); tell(); Write("r ok");
                    // closed with its X: tell the lab, then this process has nothing left to do
                    new Thread(() => { try { while (true) { bool over = w.Closed; tell(); if (over) Environment.Exit(0); Thread.Sleep(50); } } catch { Environment.Exit(1); } }) { IsBackground = true, Name = "status" }.Start();
                }
                else if (w == null) continue;
                else if (a[0] == "set") { w.Light = a[3] == "1"; w.Extra = double.Parse(a[2], CultureInfo.InvariantCulture); w.Intensity = double.Parse(a[1], CultureInfo.InvariantCulture); }
                else if (a[0] == "check") w.CheckNow();
                else if (a[0] == "note") w.Note = LoadNote.Unpack(a[1]);
            }
            if (w != null) w.Close();   // "quit", or the lab is gone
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
