using System;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;

namespace GpuLab
{
    /// <summary>
    /// Where the lab keeps its data: %ProgramData%\GpuCurveLab (machine-wide: the curve belongs to the GPU, not to a
    /// user, and the app runs elevated). Files: gpu-id.txt, settings.txt, profile.txt, load-mix.txt, scan-journal.txt, gpu-curve.txt,
    /// gpu-reapply.log. Other tools may READ gpu-curve.txt (mv &gt; 0 = a lab curve is in use) to stay off the GPU.
    /// </summary>
    internal static class LabPaths
    {
        public const string AppName = "GPU Curve Lab";

        internal static string Root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);   // never changed, except by tests\ReapplyCheck.cs

        public static string Dir
        {
            get
            {
                string d = Path.Combine(Root, "GpuCurveLab");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }

        // Administrators and SYSTEM may change what is in there, users may read it. The owner of a file gets no more than that
        // (OW): files an elevated program writes can belong to the user, and an owner can otherwise change the rights.
        private const string Rights = "O:BAD:PAI(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BU)(A;OICI;RC;;;OW)", Inherit = "O:BAD:AI";

        /// <summary>
        /// Makes the data folder one that only administrators can change. The startup task reads and writes there as SYSTEM, and
        /// ProgramData lets every account add files to a folder in it, and whoever made the folder do anything with it: a saved
        /// clock could be edited, or a link put in place of a file SYSTEM writes. Others (M-Helper) can still read everything.
        /// Runs at the lab's start, before a task is made, and first thing in every reapply. Null = done, else why not.
        /// </summary>
        public static string Secure()
        {
            string dir = Dir;
            try
            {
                if (IsLink(dir)) return dir + " is a link to another folder.";
                var d = new DirectorySecurity(); d.SetSecurityDescriptorSddlForm(Rights); Directory.SetAccessControl(dir, d);
                Inside(dir);
                return null;
            }
            catch (Exception ex) { return dir + ": " + ex.Message; }
        }

        private static bool IsLink(string path) { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }

        /// <summary>Everything in it gets the folder's rights and no others. A link is taken away (the link, not what it points to).</summary>
        private static void Inside(string dir)
        {
            foreach (string f in Directory.GetFiles(dir))
            {
                if (IsLink(f)) { File.Delete(f); continue; }
                var s = new FileSecurity(); s.SetSecurityDescriptorSddlForm(Inherit);
                try { File.SetAccessControl(f, s); } catch (FileNotFoundException) { }   // a temp file of another lab window
            }
            foreach (string sub in Directory.GetDirectories(dir))
            {
                if (IsLink(sub)) { Directory.Delete(sub, false); continue; }
                var s = new DirectorySecurity(); s.SetSecurityDescriptorSddlForm(Inherit); Directory.SetAccessControl(sub, s);
                Inside(sub);
            }
        }

        private static readonly string[] PerGpuFiles = { "profile.txt", "stock-curve.txt", "scan-journal.txt", "scan-journal-dry.txt", "gpu-curve.txt", "power-limit.txt", "load-mix.txt", "flat-load.txt", "mem-journal.txt", "mem-journal-dry.txt" };

        /// <summary>
        /// Every result here (profile, scan, saved curve) holds for one physical GPU only. Call with the GPU's identity
        /// before reading any of it: if the data belongs to another card it is moved aside (never deleted) and the lab
        /// starts clean. Returns a message when that happened, else null. Empty id = unknown GPU: nothing is touched.
        /// </summary>
        public static string BindGpu(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            try
            {
                string dir = Dir, idFile = Path.Combine(dir, "gpu-id.txt");
                string old = File.Exists(idFile) ? File.ReadAllText(idFile).Trim() : "";
                if (old == id) return null;
                string moved = null;
                var done = new System.Collections.Generic.List<string>();   // files moved aside
                if (old.Length > 0)
                {
                    string keep = Path.Combine(dir, "previous-gpu-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
                    // All or nothing (audit N-11): a file that stays locked puts back the ones already moved and leaves
                    // gpu-id.txt as it was, so the next start tries again instead of splitting the data in two.
                    try
                    {
                        foreach (string f in PerGpuFiles)
                        {
                            string src = Path.Combine(dir, f);
                            if (!File.Exists(src)) continue;
                            Directory.CreateDirectory(keep);
                            Retry(delegate { File.Move(src, Path.Combine(keep, f)); });
                            done.Add(f); moved = keep;
                        }
                        if (moved != null) File.WriteAllText(Path.Combine(keep, "gpu-id.txt"), old);
                    }
                    catch
                    {
                        // Never delete a result: a file that can't go back stays in the folder, which is then kept (audit F-02).
                        foreach (string f in done) { string back = f; try { Retry(delegate { File.Move(Path.Combine(keep, back), Path.Combine(dir, back)); }); } catch { } }
                        try
                        {
                            if (Directory.Exists(keep))
                            {
                                string kid = Path.Combine(keep, "gpu-id.txt");
                                if (File.Exists(kid) && Directory.GetFileSystemEntries(keep).Length == 1) File.Delete(kid);
                                if (Directory.GetFileSystemEntries(keep).Length == 0) Directory.Delete(keep, false);
                            }
                        }
                        catch { }
                        return "A different GPU is installed, but the earlier GPU's results could not be set aside (a file is in use). "
                             + "What is shown belongs to the other card: don't apply it. Close other lab windows and start the lab again.";
                    }
                }
                if (old.Length > 0) LabSettings.SaveRange(0, 0);   // a voltage range in mV fits only the GPU it was chosen for
                WriteAtomic(idFile, id);
                // The reapply tick box IS the scheduled task: with the saved curve set aside it shows unticked, so the task
                // goes too (it would only skip "another GPU" at every logon and wake) (audit F-14).
                if (done.Contains("gpu-curve.txt")) try { StartupTask.Remove(); } catch { }
                return moved == null ? null : "A different GPU is installed now, so the earlier profile, scan results and saved curve were set aside (" + moved + "). Profile this GPU to start.";
            }
            catch { return null; }
        }

        private static void Retry(Action a)
        {
            for (int i = 0; ; i++)
            {
                try { a(); return; }
                catch (IOException) { if (i >= 9) throw; System.Threading.Thread.Sleep(200); }   // antivirus / backup holding it
            }
        }

        /// <summary>Writes a state file so that a crash or power loss leaves either the old or the new content, never a
        /// half-written file: temp file flushed to disk, then swapped in (audit N-11).</summary>
        public static void WriteAtomic(string path, string text)
        {
            // own temp name per write: the open lab and a wake reapply may save the same file at once (audit F-11)
            string tmp = path + "." + System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] b = new System.Text.UTF8Encoding(false).GetBytes(text);
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) { fs.Write(b, 0, b.Length); fs.Flush(true); }
                Retry(delegate
                {
                    if (File.Exists(path)) File.Replace(tmp, path, null, true);
                    else File.Move(tmp, path);
                });
            }
            catch { try { File.Delete(tmp); } catch { } throw; }
        }

        /// <summary>All lines of a text file, shared with writers (another lab window, antivirus); null if missing.</summary>
        public static string[] ReadLinesShared(string path)
        {
            if (!File.Exists(path)) return null;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, System.Text.Encoding.UTF8))
                return sr.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        }

        /// <summary>
        /// Early builds kept the lab data next to the exe.
        /// When this lab first runs from such a folder and Dir holds nothing yet, copy that data into Dir once (originals
        /// kept). Returns true if something was copied. Never overwrites, never touches a Dir that already has data.
        /// </summary>
        public static bool MigrateFromExeFolder()
        {
            try
            {
                string here = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\'), dir = Dir;
                if (string.Equals(here, Path.GetFullPath(dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
                if (!File.Exists(Path.Combine(here, "profile.txt")) && !File.Exists(Path.Combine(here, "scan-journal.txt"))) return false;
                foreach (string f in new[] { "gpu-id.txt", "profile.txt", "scan-journal.txt", "gpu-curve.txt" })
                    if (File.Exists(Path.Combine(dir, f))) return false;
                bool any = false;
                foreach (string f in new[] { "profile.txt", "scan-journal.txt", "scan-journal-dry.txt", "gpu-curve.txt", "power-limit.txt", "load-mix.txt", "lab-log.txt" })
                {
                    string src = Path.Combine(here, f);
                    if (!File.Exists(src)) continue;
                    File.Copy(src, Path.Combine(dir, f), false);
                    any = true;
                }
                return any;
            }
            catch { return false; }
        }

        /// <summary>True if the stored data belongs to this GPU (or nothing is stored yet).</summary>
        public static bool DataIsFor(string id)
        {
            try
            {
                string idFile = Path.Combine(Dir, "gpu-id.txt");
                if (!File.Exists(idFile)) return true;
                return !string.IsNullOrEmpty(id) && File.ReadAllText(idFile).Trim() == id;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// power-limit.txt: the power limit the user set (mW), kept so the startup / wake reapply can put it back (the
    /// driver forgets it on reboot). No file = the card's default. Tied to the card like the other results.
    /// </summary>
    internal static class PowerStore
    {
        private static string FilePath { get { return Path.Combine(LabPaths.Dir, "power-limit.txt"); } }

        public static int LoadMw()
        {
            try
            {
                if (File.Exists(FilePath))
                    foreach (string l in File.ReadAllLines(FilePath))
                    {
                        int i = l.IndexOf('='); int v;
                        if (i > 0 && l.Substring(0, i).Trim() == "mw" && int.TryParse(l.Substring(i + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && v > 0)
                            return v;
                    }
            }
            catch { }
            return 0;
        }

        /// <summary>mw &lt;= 0 = back to the default: forget it.</summary>
        public static void SaveMw(int mw)
        {
            try
            {
                if (mw <= 0) { if (File.Exists(FilePath)) File.Delete(FilePath); }
                else LabPaths.WriteAtomic(FilePath, "mw=" + mw.ToString(CultureInfo.InvariantCulture) + "\r\n");
            }
            catch { }
        }
    }

    /// <summary>settings.txt (key=value): the user's choices that are not tied to one GPU's results.</summary>
    internal static class LabSettings
    {
        private static string FilePath { get { return Path.Combine(LabPaths.Dir, "settings.txt"); } }

        private static int Get(string key, int fallback)
        {
            try
            {
                if (File.Exists(FilePath))
                    foreach (string l in File.ReadAllLines(FilePath))
                    {
                        int i = l.IndexOf('='); int v;
                        if (i > 0 && l.Substring(0, i).Trim() == key && int.TryParse(l.Substring(i + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) && v >= 0)
                            return v;
                    }
            }
            catch { }
            return fallback;
        }

        private static void Set(string key, int value)
        {
            try
            {
                var lines = new System.Collections.Generic.List<string>();
                if (File.Exists(FilePath))
                    foreach (string l in File.ReadAllLines(FilePath))
                    {
                        int i = l.IndexOf('=');
                        if (i > 0 && l.Substring(0, i).Trim() != key) lines.Add(l);
                    }
                lines.Add(key + "=" + value.ToString(CultureInfo.InvariantCulture));
                LabPaths.WriteAtomic(FilePath, string.Join("\r\n", lines.ToArray()) + "\r\n");
            }
            catch { }
        }

        /// <summary>How far above the stock clock the auto-tuner may go (MHz). The driver's own offset range still caps it.</summary>
        public static int LoadMaxAboveStockMhz() { return Get("maxabove", Search.DefaultMaxAboveStockMhz); }
        public static void SaveMaxAboveStockMhz(int mhz) { Set("maxabove", mhz); }

        /// <summary>How far below the usual full-load voltage the scan starts (mV).</summary>
        public static int LoadBelowUsualMv() { return Math.Min(Search.MaxBelowUsualMv, Math.Max(Search.MinBelowUsualMv, Get("belowusual", Search.DefaultBelowUsualMv))); }

        /// <summary>The voltages the scan tests. "scanfrom" / "scanto" (0.3.8) are fixed voltages, 0 or missing = automatic
        /// ("belowusual" mV under the usual voltage, a setting of earlier versions, up to the usual voltage). "stepmv" follows
        /// the earlier "finevolts" tick box until it is set.</summary>
        public static ScanRange LoadRange()
        {
            int step = Get("stepmv", Get("finevolts", 0) == 1 ? ScanRange.FineStepMv : Search.PlanStepMv);
            return new ScanRange { FromMv = Get("scanfrom", 0), ToMv = Get("scanto", 0), BelowUsualMv = LoadBelowUsualMv(),
                                   StepMv = Math.Max(ScanRange.MinStepMv, Math.Min(ScanRange.MaxStepMv, step)) };
        }
        public static void SaveRange(int fromMv, int toMv) { Set("scanfrom", fromMv); Set("scanto", toMv); }
        public static void SaveStepMv(int mv) { Set("stepmv", mv); }

        /// <summary>The auto-tuner's steps and test lengths.</summary>
        public static ScanTuning LoadScanTuning()
        {
            var d = new ScanTuning();
            return new ScanTuning { CoarseMhz = Get("corestep", d.CoarseMhz), MaxBelowMhz = Get("corebelow", d.MaxBelowMhz), StepSeconds = Get("coretest", d.StepSeconds), ConfirmSeconds = Get("coreconfirm", d.ConfirmSeconds) }.Clamp();
        }
        public static void SaveScanTuning(ScanTuning t)
        {
            Set("corestep", t.CoarseMhz); Set("corebelow", t.MaxBelowMhz); Set("coretest", t.StepSeconds); Set("coreconfirm", t.ConfirmSeconds);
        }

        /// <summary>The memory scan's options.</summary>
        public static MemTuning LoadMemTuning()
        {
            var d = new MemTuning();
            return new MemTuning { StartMhz = Get("memstart", d.StartMhz), MaxMhz = Get("memmax", 0), CoarseMhz = Get("memstep", d.CoarseMhz), FineMhz = Get("memfine", d.FineMhz), MarginMhz = Get("memmargin", d.MarginMhz),
                CoarseSeconds = Get("memclimb", d.CoarseSeconds), StepSeconds = Get("memtest", d.StepSeconds), ConfirmSeconds = Get("memconfirm", d.ConfirmSeconds) }.Clamp();
        }
        public static void SaveMemTuning(MemTuning t)
        {
            Set("memstart", t.StartMhz); Set("memmax", t.MaxMhz); Set("memstep", t.CoarseMhz); Set("memfine", t.FineMhz); Set("memmargin", t.MarginMhz);
            Set("memclimb", t.CoarseSeconds); Set("memtest", t.StepSeconds); Set("memconfirm", t.ConfirmSeconds);
        }

        /// <summary>Safety margin (MHz under the scan's proofs) for the recommendations and the next Apply. An applied
        /// curve keeps the margin it was applied with (SavedCurve.Margin), so changing this never changes it behind the user's back.</summary>
        public static int LoadMarginMhz() { return Search.ClampMargin(Get("margin", Search.DefaultMarginMhz)); }
        public static void SaveMarginMhz(int mhz) { Set("margin", Search.ClampMargin(mhz)); }

        /// <summary>Point editor: lower single points of the applied curve by hand. Off by default.</summary>
        public static bool LoadPointEditor() { return Get("pointedit", 0) == 1; }
        public static void SavePointEditor(bool on) { Set("pointedit", on ? 1 : 0); }
    }
}
