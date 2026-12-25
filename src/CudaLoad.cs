using System;
using System.Globalization;
using System.Threading;

namespace GpuLab
{
    /// <summary>
    /// The scan's CUDA check, run in a CUDA helper process (see HelperLink for why): same members as when it ran here, the
    /// work itself is CudaWorker's. Launches / Mismatches / LastCudaError / Running follow the helper's status lines (sent
    /// every 50 ms while they change, and before every answer, so after a call they are never older than the call).
    /// If the helper ends or stops answering, LastCudaError says so: the scan treats that like a driver error and starts
    /// a new CudaLoad, which is a new helper with a working CUDA.
    /// </summary>
    internal sealed class CudaLoad : IDisposable
    {
        private const int OpenMs = 60000, PrepareMs = 120000, QuickMs = 10000;
        private readonly HelperLink _link = new HelperLink();
        private volatile bool _running;
        private volatile string _helperError;   // the last error the helper reported
        private double _duty = 1.0;
        private bool _paused;

        public string Error { get; private set; }
        public string DeviceName { get; private set; }
        public long Launches;
        /// <summary>The helper's count, a copy: only ClearMismatches sets it back.</summary>
        public long Mismatches;
        /// <summary>A failed launch, or the helper gone: ends the load.</summary>
        public string LastCudaError
        {
            get
            {
                string e = _helperError;
                if (e != null) return e;
                string gone = _link.Gone;
                return gone != null && gone != "closed" ? gone : null;
            }
        }
        public bool Running { get { return _running && _link.Gone == null; } }

        public double Duty
        {
            get { return _duty; }
            set { _duty = Math.Max(0.05, Math.Min(1.0, value)); _link.Send("duty " + _duty.ToString("R", CultureInfo.InvariantCulture)); }
        }
        public bool Paused
        {
            get { return _paused; }
            set { _paused = value; _link.Send("pause " + (value ? "1" : "0")); }
        }

        public CudaLoad() { _link.OnLine = Status; }

        /// <summary>"s launches mismatches running error..." from the helper.</summary>
        private void Status(string line)
        {
            if (!line.StartsWith("s ", StringComparison.Ordinal)) return;
            string[] f = line.Split(new[] { ' ' }, 5);
            if (f.Length < 4) return;
            long l, m;
            if (long.TryParse(f[1], out l)) Interlocked.Exchange(ref Launches, l);
            if (long.TryParse(f[2], out m)) Interlocked.Exchange(ref Mismatches, m);
            _running = f[3] == "1";
            _helperError = f.Length > 4 && f[4].Length > 0 ? f[4] : null;
        }

        public bool Open()
        {
            string err = _link.Start("core");
            if (err != null) { Error = err; return false; }
            string r = _link.Call("open", OpenMs);
            if (r == null) { Error = _link.Gone; return false; }
            if (r.StartsWith("ok", StringComparison.Ordinal))
            {
                DeviceName = r.Length > 3 ? r.Substring(3) : null;
                Duty = _duty; Paused = _paused;   // set before the helper ran: it gets them now
                return true;
            }
            Error = r.StartsWith("err ", StringComparison.Ordinal) ? r.Substring(4) : r;
            return false;
        }

        /// <summary>Calibrate and take the reference result now (stock curve). False + LastCudaError on failure.</summary>
        public bool Prepare()
        {
            string r = _link.Call("prepare", PrepareMs);
            if (r == null) return false;   // LastCudaError = the link's reason
            if (r == "ok") return true;
            _helperError = r.StartsWith("err ", StringComparison.Ordinal) ? r.Substring(4) : r;
            return false;
        }

        public void Start()
        {
            if (Running) return;
            _helperError = null;
            _link.Call("start", QuickMs);
        }

        /// <summary>False = the helper's worker is still inside the driver (a hung GPU), or the helper did not answer.</summary>
        public bool Stop()
        {
            string r = _link.Call("stop", QuickMs);
            _running = false;
            return r == "1";
        }

        /// <summary>Before a step: wrong results until now belong to an earlier clock. The count is the helper's, so it is cleared
        /// there; its status comes before the answer, so Mismatches is 0 (or new wrong results) on return. From 0.3.11.1 to
        /// 0.3.12.2 only the copy here was cleared: the next status line brought the old count back, and after one wrong
        /// result every step of the scan failed at once (issue 5).</summary>
        public void ClearMismatches() { _link.Call("clear", QuickMs); }

        /// <summary>From now on the helper puts the curve back to stock if the lab dies (the scan: a clock under test must not stay on the GPU).</summary>
        public void Guard() { _link.Send("guard"); }

        public void ResetReference() { _link.Call("reset", QuickMs); }

        /// <summary>Ends the helper: whatever state its CUDA is in goes with it.</summary>
        public void Dispose()
        {
            _running = false;
            _link.Close(4000);   // the helper's own clean-up waits up to 3 s for a worker inside the driver
        }
    }
}
