using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Web.Script.Serialization;

namespace GpuLab
{
    /// <summary>
    /// "Install PawnIO" in the overlay options. PawnIO is not in this exe: the official installer comes from its own GitHub release, and only
    /// when the user asks. The lab runs as administrator, so the file must match GitHub's SHA-256 and carry a valid signature of PawnIO's author.
    /// </summary>
    internal static class PawnIoSetup
    {
        public const string Page = "https://github.com/namazso/PawnIO.Setup/releases";
        private const string Api = "https://api.github.com/repos/namazso/PawnIO.Setup/releases/latest", Asset = "PawnIO_setup.exe", Signer = "CN=namazso.eu";
        public const string What = "PawnIO is a free, open-source driver that lets programs read the PC's sensors. The overlay uses it for the CPU temperature. Nothing else in the lab needs it.";

        /// <summary>Tests put their own answer here.</summary>
        internal static Func<bool> Look = PawnIo.Installed;
        public static bool Missing { get { return !Look(); } }

        /// <summary>Downloads, checks and installs it without questions. say = progress for the user. Null = done, "restart" = after a restart of the
        /// PC, else what went wrong. Call it off the window's thread.</summary>
        public static string Install(Action<string> say)
        {
            string file = null;
            try
            {
                say("Downloading PawnIO…"); file = Path.Combine(LabPaths.Dir, "PawnIO_setup-" + Guid.NewGuid().ToString("N") + ".exe"); string hash; Fetch(file, out hash);
                // Held open from the check to the end of the installation: nobody can swap the file in between.
                using (var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Check(hold, file, hash); say("Installing PawnIO…");
                    using (Process p = Process.Start(new ProcessStartInfo(file, "-install -silent") { UseShellExecute = false, CreateNoWindow = true }))
                    {
                        if (!p.WaitForExit(180000)) return "the installer did not finish within 3 minutes";
                        if (p.ExitCode == 3010) return "restart"; if (p.ExitCode != 0) return "the installer reported error " + p.ExitCode;
                    }
                }
                for (int i = 0; i < 20 && Missing; i++) Thread.Sleep(250);
                return Missing ? "restart" : null;
            }
            catch (Exception ex) { return ex.Message.TrimEnd('.'); }
            finally { if (file != null) for (int i = 0; i < 5 && File.Exists(file); i++) try { File.Delete(file); } catch { Thread.Sleep(300); } }
        }

        internal static void Fetch(string file, out string hash)
        {
            string json, url = null; hash = null; long size = 0;
            using (WebResponse r = Updater.Request(Api).GetResponse()) using (var sr = new StreamReader(r.GetResponseStream())) json = sr.ReadToEnd();
            var rel = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>; object list = null; if (rel != null) rel.TryGetValue("assets", out list);
            if (list is IEnumerable)
                foreach (object o in (IEnumerable)list)
                {
                    var a = o as Dictionary<string, object>; object n, u, d, z; if (a == null || !a.TryGetValue("name", out n) || n as string != Asset) continue;
                    if (a.TryGetValue("browser_download_url", out u)) url = u as string; if (a.TryGetValue("size", out z)) size = Convert.ToInt64(z);
                    if (a.TryGetValue("digest", out d) && d is string && ((string)d).StartsWith("sha256:")) hash = ((string)d).Substring(7).ToLowerInvariant();
                }
            if (hash == null || !Updater.SafeUrl(url, true) || !url.StartsWith("https://github.com/namazso/PawnIO.Setup/")) throw new InvalidOperationException("the official download was not found on GitHub");
            HttpWebRequest q = Updater.Request(url); q.Accept = "application/octet-stream";
            using (WebResponse r = q.GetResponse())
            {
                if (!Updater.SafeUrl(r.ResponseUri.AbsoluteUri, true)) throw new InvalidOperationException("the download was redirected away from GitHub");
                using (Stream src = r.GetResponseStream()) using (var dst = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var b = new byte[65536]; int n; long done = 0;
                    while ((n = src.Read(b, 0, b.Length)) > 0) { dst.Write(b, 0, n); done += n; if (done > 64L * 1024 * 1024) throw new InvalidOperationException("the download is far larger than PawnIO"); }
                    if (size > 0 && done != size) throw new InvalidOperationException("the download is incomplete");
                }
            }
        }

        /// <summary>Throws unless this is the file GitHub lists, signed by PawnIO's author.</summary>
        internal static void Check(Stream open, string file, string hash)
        {
            using (SHA256 sha = SHA256.Create()) if (BitConverter.ToString(sha.ComputeHash(open)).Replace("-", "").ToLowerInvariant() != hash) throw new InvalidOperationException("the download does not match GitHub's SHA-256");
            string who = ""; try { using (var c = new X509Certificate2(X509Certificate.CreateFromSignedFile(file))) who = c.Subject; } catch (CryptographicException) { }
            if (!Signed(file) || Array.IndexOf(who.Split(new[] { ", " }, StringSplitOptions.None), Signer) < 0) throw new InvalidOperationException("the download is not signed by PawnIO's author");
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TrustFile { public int Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr Handle, Subject; }
        [StructLayout(LayoutKind.Sequential)] private struct TrustData { public int Size; public IntPtr Policy, Sip; public int Ui, Revocation, Choice; public IntPtr File; public int State; public IntPtr StateData, Url; public int Flags, Context; public IntPtr Settings; }
        [DllImport("wintrust.dll")] private static extern int WinVerifyTrust(IntPtr window, [In] ref Guid action, ref TrustData data);

        /// <summary>Windows' own check: signed, unchanged, and the certificate leads to a trusted root.</summary>
        internal static bool Signed(string file)
        {
            var f = new TrustFile { Size = Marshal.SizeOf(typeof(TrustFile)), Path = file }; IntPtr p = Marshal.AllocHGlobal(f.Size);
            try
            {
                Marshal.StructureToPtr(f, p, false); var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                var d = new TrustData { Size = Marshal.SizeOf(typeof(TrustData)), Ui = 2, Choice = 1, File = p };       // no window; one file; no state kept
                return WinVerifyTrust(new IntPtr(-1), ref action, ref d) == 0;
            }
            finally { Marshal.DestroyStructure(p, typeof(TrustFile)); Marshal.FreeHGlobal(p); }
        }
    }
}
