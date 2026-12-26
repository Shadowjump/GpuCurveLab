// In-app updates from the GitHub releases of Shadowjump/GpuCurveLab: check at start, download on the user's click,
// verify (size + SHA-256 from GitHub's asset digest, else the hash in the release notes + assembly name and version),
// swap the exe in place (a running exe may be renamed, not overwritten) and start the new one, which waits for this
// process to end. Same path, so the reapply task keeps working. Never installs on its own.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace GpuLab
{
    internal sealed class UpdateInfo
    {
        public Version Version;
        public string Tag, PageUrl, AssetUrl, Sha256;   // Sha256: lower-case hex, never null when Check returns this
        public long Size;
    }

    internal static class Updater
    {
        public const string Repo = "Shadowjump/GpuCurveLab";
        private const string AssetName = "GpuCurveLab.exe";
        public static string ReleasesPage { get { return "https://github.com/" + Repo + "/releases"; } }

        /// <summary>This build's version, as x.y.z (four parts compared, the fourth shown only when it is not 0).</summary>
        public static Version Current { get { return Norm(Assembly.GetExecutingAssembly().GetName().Version); } }
        public static string Text(Version v) { return v.Revision > 0 ? v.ToString(4) : v.ToString(3); }

        private static Version Norm(Version v)
        {
            return v == null ? new Version(0, 0, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }

        internal static HttpWebRequest Request(string url)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2 (GitHub refuses older)
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.UserAgent = "GpuCurveLab-updater";
            r.Accept = "application/vnd.github+json";
            r.Timeout = 15000; r.ReadWriteTimeout = 30000;
            return r;
        }

        /// <summary>The latest release if it is newer than this build and has a verifiable exe; else null. Throws on
        /// network / parse errors (the caller stays quiet about those at start).</summary>
        public static UpdateInfo Check()
        {
            string json;
            using (var resp = Request("https://api.github.com/repos/" + Repo + "/releases/latest").GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream())) json = sr.ReadToEnd();
            var rel = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            if (rel == null) return null;
            if (Bool(rel, "draft") || Bool(rel, "prerelease")) return null;
            string tag = Str(rel, "tag_name");
            Version v;
            if (string.IsNullOrEmpty(tag) || !Version.TryParse(tag.TrimStart('v', 'V'), out v)) return null;
            v = Norm(v);
            if (v <= Current) return null;
            // Links from the response are only used if they are https on GitHub's own hosts (audit N-02): the page link
            // is opened through Explorer from an elevated process, the asset link is downloaded.
            string page = Str(rel, "html_url");
            var info = new UpdateInfo { Version = v, Tag = tag, PageUrl = SafeUrl(page, false) ? page : ReleasesPage };
            var assets = rel.ContainsKey("assets") ? rel["assets"] as IEnumerable : null;
            if (assets != null)
                foreach (object o in assets)
                {
                    var a = o as Dictionary<string, object>;
                    if (a == null || !string.Equals(Str(a, "name"), AssetName, StringComparison.OrdinalIgnoreCase)) continue;
                    string au = Str(a, "browser_download_url");
                    info.AssetUrl = SafeUrl(au, true) ? au : null;
                    object size; if (a.TryGetValue("size", out size)) info.Size = Convert.ToInt64(size, System.Globalization.CultureInfo.InvariantCulture);
                    string d = Str(a, "digest");   // "sha256:<hex>" on assets GitHub hashed itself
                    if (d != null && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) info.Sha256 = d.Substring(7).ToLowerInvariant();
                }
            if (info.Sha256 == null)
            {
                // Older assets have no digest: take the SHA-256 the release notes give for GpuCurveLab.exe.
                Match m = Regex.Match(Str(rel, "body") ?? "", @"SHA-?256[^\n]*?\b([0-9A-Fa-f]{64})\b");
                if (m.Success) info.Sha256 = m.Groups[1].Value.ToLowerInvariant();
            }
            if (info.AssetUrl == null || info.Sha256 == null) return null;   // nothing we could verify: don't offer it
            return info;
        }

        /// <summary>https, a GitHub host (download: also its githubusercontent.com CDN), no quotes / spaces / control
        /// characters that could break out of the Explorer argument.</summary>
        public static bool SafeUrl(string url, bool download)
        {
            Uri u;
            if (string.IsNullOrEmpty(url) || url.Length > 2000 || !Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            foreach (char c in url) if (c <= ' ' || c == '"' || c == '\\' || c == '<' || c == '>' || c == '^' || c == '|' || c == '`' || c == 127) return false;
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || !string.IsNullOrEmpty(u.UserInfo)) return false;
            string h = u.Host.ToLowerInvariant();
            if (h == "github.com") return true;
            return download && (h == "objects.githubusercontent.com" || h == "release-assets.githubusercontent.com" || h.EndsWith(".githubusercontent.com"));
        }

        private static string Str(Dictionary<string, object> d, string k) { object o; return d.TryGetValue(k, out o) ? o as string : null; }
        private static bool Bool(Dictionary<string, object> d, string k) { object o; return d.TryGetValue(k, out o) && o is bool && (bool)o; }

        public static string ExePath { get { return Process.GetCurrentProcess().MainModule.FileName; } }
        private static string DownloadPath { get { return ExePath + ".download"; } }

        /// <summary>Downloads and checks the new exe next to this one. progress(0..100) is called on the calling
        /// (worker) thread. Returns the verified file's path; throws with a readable message.</summary>
        public static string Download(UpdateInfo u, Action<int> progress)
        {
            if (string.IsNullOrEmpty(u.AssetUrl)) throw new InvalidOperationException("this release has no download");
            string tmp = DownloadPath;
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            // Everything from the first byte on is inside one try: a dropped connection, a timeout or a failed check
            // never leaves a partial .download behind (audit N-13).
            try
            {
                var req = Request(u.AssetUrl); req.Accept = "application/octet-stream";
                using (var resp = req.GetResponse())
                {
                    // GitHub redirects the download to its CDN: the address it ends at must be GitHub's too (N-02).
                    if (!SafeUrl(resp.ResponseUri.AbsoluteUri, true)) throw new InvalidOperationException("the download was redirected away from GitHub");
                    using (var src = resp.GetResponseStream())
                    using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        long total = u.Size > 0 ? u.Size : resp.ContentLength, done = 0;
                        byte[] buf = new byte[65536]; int n, last = -1;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            dst.Write(buf, 0, n); done += n;
                            if (done > 64L * 1024 * 1024) throw new InvalidOperationException("the download is far larger than the app");
                            int pct = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
                            if (pct != last) { last = pct; progress(pct); }
                        }
                    }
                }
                var fi = new FileInfo(tmp);
                if (u.Size > 0 && fi.Length != u.Size) throw new InvalidOperationException("the download is incomplete");
                string hash;
                using (var sha = SHA256.Create()) using (var f = File.OpenRead(tmp)) hash = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                if (hash != u.Sha256) throw new InvalidOperationException("the download does not match the release's SHA-256");
                AssemblyName an = AssemblyName.GetAssemblyName(tmp);
                if (!string.Equals(an.Name, "GpuCurveLab", StringComparison.OrdinalIgnoreCase) || Norm(an.Version) != u.Version)
                    throw new InvalidOperationException("the downloaded file is not GPU Curve Lab " + Text(u.Version));
                return tmp;
            }
            catch { try { File.Delete(tmp); } catch { } throw; }
        }

        /// <summary>Puts the verified file in place of this exe and starts it. The caller then closes the app.</summary>
        public static void InstallAndRestart(string downloaded, Version from)
        {
            string exe = ExePath, old = exe + ".old";
            try { if (File.Exists(old)) File.Delete(old); }
            catch { old = exe + "." + DateTime.Now.Ticks + ".old"; }
            File.Move(exe, old);                                   // allowed while running
            try { File.Move(downloaded, exe); }
            catch { try { File.Move(old, exe); } catch { } throw; }
            var psi = new ProcessStartInfo(exe, "--updated " + Text(from) + " --waitpid " + Process.GetCurrentProcess().Id)
            { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false };
            try { Process.Start(psi); }
            catch { try { File.Delete(exe); File.Move(old, exe); } catch { } throw; }
        }

        /// <summary>At start: wait for the instance that updated us to finish closing...</summary>
        public static void WaitForOld(string[] args)
        {
            int i = Array.IndexOf(args, "--waitpid"); int pid;
            if (i >= 0 && i + 1 < args.Length && Inv.TryInt(args[i + 1], out pid))
                try { using (Process old = Process.GetProcessById(pid)) old.WaitForExit(20000); } catch { }   // already gone: fine
        }

        /// <summary>...then remove what it left.</summary>
        public static void AfterUpdate(string[] args)
        {
            try
            {
                string exe = ExePath, dir = Path.GetDirectoryName(exe), name = Path.GetFileName(exe);
                foreach (string f in Directory.GetFiles(dir, name + "*.old")) try { File.Delete(f); } catch { }
                if (File.Exists(exe + ".download")) try { File.Delete(exe + ".download"); } catch { }
            }
            catch { }
        }

        /// <summary>The version we were updated from ("--updated 0.2.0"), or null.</summary>
        public static string UpdatedFrom(string[] args)
        {
            int i = Array.IndexOf(args, "--updated");
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
