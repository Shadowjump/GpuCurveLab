using System;
using System.Globalization;

namespace GpuLab
{
    /// <summary>
    /// The memory scan's VRAM test, run in a CUDA helper process (see HelperLink for why): same members as when it ran
    /// here, the work itself is VramWorker's. After a CUDA error (or a helper that stopped answering) the memory scan
    /// disposes this and opens a new one: a new helper, with a working CUDA, where the old process could only answer 700.
    /// </summary>
    internal sealed class VramTest : IDisposable
    {
        private const int OpenMs = 60000, PassMs = 60000;
        private readonly HelperLink _link = new HelperLink();

        public string Error { get; private set; }
        /// <summary>Bytes under test (most of the free VRAM).</summary>
        public long Bytes { get; private set; }
        public long TotalBytes { get; private set; }

        /// <param name="share">how much of the free VRAM to take (the rest stays for Windows and the screen)</param>
        public bool Open(double share)
        {
            string err = _link.Start("vram");
            if (err != null) { Error = err; return false; }
            string r = _link.Call("open " + share.ToString("R", CultureInfo.InvariantCulture), OpenMs);
            if (r == null) { Error = _link.Gone; return false; }
            string[] f = r.Split(' ');
            long b, t;
            if (f.Length == 3 && f[0] == "ok" && long.TryParse(f[1], out b) && long.TryParse(f[2], out t)) { Bytes = b; TotalBytes = t; return true; }
            Error = r.StartsWith("err ", StringComparison.Ordinal) ? r.Substring(4) : r;
            return false;
        }

        /// <summary>One pass (see VramWorker.Pass): the wrong 16-byte pieces. Throws on a CUDA / driver error or a helper
        /// that ended or stopped answering.</summary>
        public long Pass(out double gbps)
        {
            string r = Answer(_link.Call("pass", PassMs));
            string[] f = r.Split(' ');
            long bad;
            if (f.Length != 3 || f[0] != "ok" || !long.TryParse(f[1], out bad) || !double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out gbps))
                throw new InvalidOperationException("the memory test helper gave a wrong answer: " + r);
            return bad;
        }

        /// <summary>Writes the whole buffer, runs 'between' here (the memory scan switches the memory clock down and up
        /// there), then reads it all back (see VramWorker.Hold). Throws like Pass.</summary>
        public long Hold(Action between)
        {
            string r = Answer(_link.Call("hold", PassMs));
            if (r != "between") throw new InvalidOperationException("the memory test helper gave a wrong answer: " + r);
            try { between(); }
            finally { r = Answer(_link.Call("go", PassMs)); }
            string[] f = r.Split(' ');
            long bad;
            if (f.Length != 2 || f[0] != "ok" || !long.TryParse(f[1], out bad)) throw new InvalidOperationException("the memory test helper gave a wrong answer: " + r);
            return bad;
        }

        /// <summary>"ex message" = the helper's CUDA error; null = no answer.</summary>
        private string Answer(string r)
        {
            if (r == null) throw new InvalidOperationException(_link.Gone ?? "the memory test helper ended");
            if (r.StartsWith("ex ", StringComparison.Ordinal)) throw new InvalidOperationException(r.Substring(3));
            return r;
        }

        /// <summary>Ends the helper: whatever state its CUDA is in goes with it.</summary>
        public void Dispose() { _link.Close(3000); }
    }
}
