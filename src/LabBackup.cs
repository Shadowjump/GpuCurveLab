using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// Settings > Export / Import: the profile, the scan results and the lab's settings in one text file, so a new Windows needs no new scan.
    /// Only for the same card: every chip is different, also of the same model, and a clock proved on one can crash another (gpu-id.txt has
    /// the driver's id of the card, the same after a reinstall). What is applied is not in it: no curve, power limit or startup task.
    /// The file can come from anywhere and the lab runs elevated: only known names are taken, and only as text for the lab's own files.
    /// </summary>
    internal sealed class LabBackup
    {
        internal const string Head = "GPU Curve Lab backup 1", Ext = ".gpulab", Arg = "--import", Staged = "import.staged";
        private const int MaxBytes = 32 * 1024 * 1024;
        /// <summary>They belong together: an import replaces all of them, also with nothing.</summary>
        private static readonly string[] Results = { "profile.txt", "stock-curve.txt", "load-mix.txt", "scan-journal.txt", "mem-journal.txt" };
        private static readonly string[] Settings = { "settings.txt", "overlay.txt", "view.txt" };

        public string Gpu = "", Id = "", Made = "";
        private readonly Dictionary<string, string[]> _files = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        public bool HasResults { get { return _files.ContainsKey("profile.txt") || _files.ContainsKey("scan-journal.txt") || _files.ContainsKey("mem-journal.txt"); } }

        /// <summary>What the data folder holds now, as the file's text.</summary>
        public static string Export(string gpu)
        {
            string idFile = Path.Combine(LabPaths.Dir, "gpu-id.txt"), id = File.Exists(idFile) ? File.ReadAllText(idFile).Trim() : "";
            if (id.Length == 0) throw new InvalidOperationException("The lab doesn't know this graphics card yet, so there is nothing to export.");
            var b = new StringBuilder(); bool any = false;
            Action<string> line = s => b.Append(s).Append("\r\n");
            line(Head); line("gpu " + gpu); line("id " + id); line("made " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)); line("lab " + Updater.Text(Updater.Current));
            foreach (string f in Results.Concat(Settings))
            {
                string[] l = LabPaths.ReadLinesShared(Path.Combine(LabPaths.Dir, f)); if (l == null) continue;
                if (l.Length > 0 && l[l.Length - 1].Length == 0) l = l.Take(l.Length - 1).ToArray();   // the last line's end
                any |= l.Length > 0 && Results.Contains(f); line("== " + f + " " + l.Length); foreach (string s in l) line(s);
            }
            if (!any) throw new InvalidOperationException("There are no results to export yet.");
            line("== end"); return b.ToString();
        }

        /// <summary>Throws with a readable message when it is not a whole backup file.</summary>
        public static LabBackup Parse(string text)
        {
            string[] l = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None); var k = new LabBackup();
            if (l[0].Trim('\uFEFF') != Head) throw new InvalidOperationException(l[0].Trim('\uFEFF').StartsWith("GPU Curve Lab backup ") ? "This file is from a newer GPU Curve Lab. Update the lab first." : "This is not a GPU Curve Lab export.");
            int i = 1;
            for (; i < l.Length && !l[i].StartsWith("== "); i++)
            {
                int sp = l[i].IndexOf(' '); if (sp < 0) continue; string v = l[i].Substring(sp + 1).Trim();
                switch (l[i].Substring(0, sp)) { case "gpu": k.Gpu = v; break; case "id": k.Id = v; break; case "made": k.Made = v; break; }
            }
            while (i < l.Length && l[i] != "== end")
            {
                string[] h = l[i].Split(' '); int n;
                if (h.Length != 3 || h[0] != "==" || !Inv.TryInt(h[2], out n) || n < 0 || n > l.Length - i - 1) break;
                if ((Results.Contains(h[1]) || Settings.Contains(h[1])) && !k._files.ContainsKey(h[1])) k._files[h[1]] = l.Skip(i + 1).Take(n).ToArray();   // other names (a later version's): left out
                i += n + 1;
            }
            if (i >= l.Length || l[i] != "== end" || k.Id.Length == 0 || !k.HasResults) throw new InvalidOperationException("The file is damaged or incomplete.");
            return k;
        }

        public static string Read(string path)
        {
            if (new FileInfo(path).Length > MaxBytes) throw new InvalidOperationException("This is not a GPU Curve Lab export.");
            return File.ReadAllText(path, Encoding.UTF8);
        }

        /// <summary>Puts the staged file in place (--import, before any window reads the data). What was there is kept in a folder of its own:
        /// its path is returned, null = nothing was staged. When a write fails, everything is put back and it throws.</summary>
        public static string Apply()
        {
            string dir = LabPaths.Dir, st = Path.Combine(dir, Staged); if (!File.Exists(st)) return null;
            string keep = Path.Combine(dir, "before-import-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)); string[] all = Results.Concat(Settings).ToArray();
            try
            {
                LabBackup k = Parse(File.ReadAllText(st, Encoding.UTF8));
                if (!LabPaths.DataIsFor(k.Id)) throw new InvalidOperationException("The results are from another graphics card.");
                Directory.CreateDirectory(keep);
                foreach (string f in all) if (File.Exists(Path.Combine(dir, f))) File.Copy(Path.Combine(dir, f), Path.Combine(keep, f), true);
                try
                {
                    foreach (string f in all)
                    {
                        string[] l; string at = Path.Combine(dir, f);
                        if (k._files.TryGetValue(f, out l)) LabPaths.WriteAtomic(at, string.Concat(l.Select(s => s + "\r\n").ToArray()));
                        else if (Results.Contains(f)) File.Delete(at);
                    }
                }
                catch
                {
                    foreach (string f in all) { string was = Path.Combine(keep, f), at = Path.Combine(dir, f); try { if (File.Exists(was)) File.Copy(was, at, true); else File.Delete(at); } catch { } }
                    throw;
                }
                return keep;
            }
            finally { try { File.Delete(st); } catch { } }
        }

        /// <summary>At the start after an import: applies it and says so.</summary>
        public static void AtStart()
        {
            try
            {
                string keep = Apply(); if (keep == null) return;
                MessageBox.Show("The results are in. Nothing was applied to the GPU: choose a setting and press Apply.\n\nWhat the lab had before is kept in\n" + keep, LabPaths.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { MessageBox.Show("The import did not work, so nothing was changed.\n\n" + ex.Message, LabPaths.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
    }

    internal sealed partial class LabForm
    {
        private void ExportResults(Form owner)
        {
            try
            {
                string gpu = _nvml.Name ?? "", text = LabBackup.Export(gpu), name = "GPU Curve Lab " + gpu.Replace("NVIDIA ", "").Replace("GeForce ", "") + " " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + LabBackup.Ext;
                foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
                using (var d = new SaveFileDialog { Title = "Export results", FileName = name, DefaultExt = LabBackup.Ext, Filter = "GPU Curve Lab results|*" + LabBackup.Ext, InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
                {
                    if (d.ShowDialog(owner) != DialogResult.OK) return;
                    File.WriteAllText(d.FileName, text, new UTF8Encoding(false));
                    MessageBox.Show(owner, "Saved:\n" + d.FileName + "\n\nBefore you reinstall Windows, copy it to another drive or a USB stick. It works for this graphics card only.", "Export results", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Export results", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private void ImportResults(Form owner)
        {
            try
            {
                if (Blocked()) return;
                if (LabBusy || MemScanRunning || (_memForm != null && !_memForm.IsDisposed) || ScanLock.HeldElsewhere()) throw new InvalidOperationException("Finish or stop the profile, scan or load test first, and close the memory window.");
                using (var d = new OpenFileDialog { Title = "Import results", Filter = "GPU Curve Lab results|*" + LabBackup.Ext + "|All files|*.*", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
                {
                    if (d.ShowDialog(owner) != DialogResult.OK) return;
                    string text = LabBackup.Read(d.FileName); LabBackup k = LabBackup.Parse(text);
                    if (string.IsNullOrEmpty(_nvml.Identity) || k.Id != _nvml.Identity)
                        throw new InvalidOperationException("These results are from another graphics card" + (k.Gpu.Length > 0 ? " (" + k.Gpu + ")" : "") + ".\n\nEvery card is different, even two of the same model: what is stable on one can crash the other. Scan this one.");
                    if (MessageBox.Show(owner, "Import the results from " + k.Made + "?\n\nThey replace the profile, scan results and settings the lab has now (those are kept in a folder). The lab restarts. Nothing is applied to the GPU.",
                        "Import results", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                    LabPaths.WriteAtomic(Path.Combine(LabPaths.Dir, LabBackup.Staged), text);
                }
                try { Process.Start(new ProcessStartInfo(Updater.ExePath, "--waitpid " + Process.GetCurrentProcess().Id + " " + LabBackup.Arg) { WorkingDirectory = Path.GetDirectoryName(Updater.ExePath), UseShellExecute = false }).Dispose(); }
                catch { File.Delete(Path.Combine(LabPaths.Dir, LabBackup.Staged)); throw; }
                owner.Close(); Close();   // the new instance waits for this one to end
            }
            catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Import results", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
    }
}
