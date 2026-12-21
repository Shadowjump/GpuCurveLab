using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace GpuLab
{
    /// <summary>
    /// The lab's end of a CUDA helper: a second copy of GpuCurveLab.exe, started with --cuda-helper, that runs the CUDA work
    /// (CudaWorker / VramWorker) for the lab and talks over its stdin / stdout, one line per message.
    ///
    /// Why a second process: a clock that is too high can make a CUDA kernel fail with error 700 (an illegal memory address),
    /// and CUDA then refuses all further work in that process, new contexts included ("cuCtxCreate 700"), until the process
    /// ends. Measured on an RTX 5080, driver 621.24: three new contexts in the same process, all 700; a new process at once, 0.
    /// The test used to run inside the lab, so after one such failure the restart tries could never work and Continue failed
    /// the same way until the lab was closed (issue 5: testers restarted the PC). Now the helper is thrown away and a new
    /// one started; the lab itself never loads nvcuda.dll.
    ///
    /// Lines from the helper: "r ..." answers the last call, anything else goes to OnLine (status).
    /// </summary>
    internal sealed class HelperLink : IDisposable
    {
        public const string Arg = "--cuda-helper";

        private Process _p;
        private StreamWriter _in;
        private Thread _reader;
        private readonly BlockingCollection<string> _replies = new BlockingCollection<string>();
        private readonly object _call = new object();
        private volatile bool _closing;

        /// <summary>A status line (not an answer). Runs on the reader thread.</summary>
        public Action<string> OnLine;
        /// <summary>The helper ended or stopped answering: why. Set once; calls fail from then on.</summary>
        public volatile string Gone;

        /// <summary>Starts the helper ("core" or "vram"). Null = running, else why not.</summary>
        public string Start(string kind)
        {
            try
            {
                var si = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, Arg + " " + kind)
                {
                    UseShellExecute = false, CreateNoWindow = true, ErrorDialog = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                };
                _p = Process.Start(si);
                _in = new StreamWriter(_p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                _reader = new Thread(Read) { IsBackground = true, Name = "HelperLink " + kind };
                _reader.Start();
                return null;
            }
            catch (Exception ex) { Gone = "the CUDA helper could not start: " + ex.Message; return Gone; }
        }

        private void Read()
        {
            Process p = _p;
            try
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (line.StartsWith("r ", StringComparison.Ordinal) || line == "r") _replies.Add(line.Length > 2 ? line.Substring(2) : "");
                    else { Action<string> h = OnLine; if (h != null) h(line); }
                }
            }
            catch { }
            if (Gone == null)
            {
                string code = "";
                try { if (p.WaitForExit(500)) code = " (exit code " + p.ExitCode + ")"; } catch { }
                Gone = _closing ? "closed" : "the CUDA helper ended" + code;
            }
            _replies.Add(null);   // wakes a waiting call
        }

        /// <summary>Sends one line, no answer expected.</summary>
        public void Send(string line)
        {
            if (Gone != null) return;
            try { lock (_in) _in.WriteLine(line); } catch { }
        }

        /// <summary>
        /// Sends one line and waits for its answer. Null = no answer (helper gone, or none within the time: then it is
        /// stopped, since a helper stuck in the driver is no use and a new one is the way on); Gone says why.
        /// </summary>
        public string Call(string line, int timeoutMs)
        {
            lock (_call)
            {
                if (Gone != null) return null;
                string stale;
                while (_replies.TryTake(out stale)) { }
                try { lock (_in) _in.WriteLine(line); }
                catch (Exception ex) { if (Gone == null) Gone = "the CUDA helper ended (" + ex.Message + ")"; return null; }
                string r;
                if (_replies.TryTake(out r, timeoutMs) && r != null) return r;
                if (Gone == null) Gone = "the CUDA helper stopped answering (\"" + line.Split(' ')[0] + "\", " + timeoutMs / 1000 + " s)";
                Kill();
                return null;
            }
        }

        private void Kill()
        {
            Process p = _p;
            try { if (p != null && !p.HasExited) p.Kill(); } catch { }   // no wait: a process inside the driver ends when the driver lets it
        }

        /// <summary>Asks the helper to quit, waits up to 'waitMs', then stops it.</summary>
        public void Dispose() { Close(3000); }

        public void Close(int waitMs)
        {
            if (_p == null) return;
            _closing = true;
            try { if (Gone == null) lock (_in) _in.WriteLine("quit"); } catch { }
            try { if (!_p.WaitForExit(waitMs)) Kill(); } catch { }
            // not disposed: the reader thread may still be reading its output; the process object goes with the GC
        }
    }
}
