using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Threading;

namespace GpuLab
{
    /// <summary>
    /// M-Helper has the same overlay, and its settings win: while its overlay is on, the lab's stays away, and a shortcut set
    /// there is the lab overlay's shortcut too. Only reads M-Helper's settings file.
    /// </summary>
    internal sealed class OvlMHelper
    {
        public bool OverlayOn;    // M-Helper is running with its game overlay switched on (its shortcut may have hidden it)
        public bool HasHotkey;    // M-Helper is installed and its overlay has a shortcut
        public int Mods, Vk;

        public bool Same(OvlMHelper o) { return OverlayOn == o.OverlayOn && HasHotkey == o.HasHotkey && Mods == o.Mods && Vk == o.Vk; }

        /// <summary>Looks at this PC. Tests put their own here.</summary>
        internal static Func<OvlMHelper> Look = OnThisPc;

        private static bool _ran; private static string _ini;   // where the running M-Helper keeps its settings

        private static OvlMHelper OnThisPc()
        {
            bool runs = Runs();
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "M-Helper", "m-helper.ini");
            if (runs && !_ran) _ini = Portable() ?? installed;
            _ran = runs;
            string ini = runs ? _ini : installed;
            string[] lines = null;
            // Not running: only when it is still installed, not for settings an uninstall left behind.
            try { if (runs || File.Exists(Path.Combine(Path.GetDirectoryName(ini), "M-Helper.exe"))) lines = LabPaths.ReadLinesShared(ini); } catch { }
            return Parse(lines, runs);
        }

        /// <summary>m-helper.ini: key=value, yes / no as True / False. Defaults as in M-Helper 1.0.56.</summary>
        internal static OvlMHelper Parse(string[] lines, bool running)
        {
            var v = new Dictionary<string, string>();
            foreach (string l in lines ?? new string[0]) { int i = l.IndexOf('='); if (i > 0) v[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim(); }
            Func<string, bool, bool> yes = (k, d) => { string s; bool b; return v.TryGetValue(k, out s) && bool.TryParse(s, out b) ? b : d; };
            Func<string, int, int> num = (k, d) => { string s; int n; return v.TryGetValue(k, out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) ? n : d; };
            var r = new OvlMHelper { OverlayOn = running && yes("Cat.Overlay", true) && yes("Ovl.Enabled", false), HasHotkey = yes("Ovl.Hotkey", false), Mods = num("Ovl.HotkeyMods", 7), Vk = num("Ovl.HotkeyVk", 0x4F) };
            if (r.Vk <= 0 || r.Vk > 255 || (r.Mods & ~15) != 0) { r.Mods = 7; r.Vk = 0x4F; }
            return r;
        }

        private static bool Runs()
        {
            try { Mutex.OpenExisting(@"Global\M-Helper.SingleInstance", MutexRights.Synchronize).Dispose(); return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch { return false; }
        }

        // Portable: its settings sit next to the exe. Null = not portable, or not known.
        private static string Portable()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("M-Helper"))
                    using (p) { string ini = Path.Combine(Path.GetDirectoryName(p.MainModule.FileName), "m-helper.ini"); if (File.Exists(ini)) return ini; }
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// M-Helper's shortcut while its overlay is off. Watched, not registered: Windows gives a shortcut to one program only, and
    /// M-Helper asks once, at its start. If the lab held it, M-Helper would be left without. UI thread.
    /// </summary>
    internal sealed class OvlKeyWatch : IDisposable
    {
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        private readonly System.Windows.Forms.Timer _t = new System.Windows.Forms.Timer { Interval = 50 };
        private readonly Action _hit;
        private int _mods, _vk;
        private bool _was = true;   // still held from recording it, or from the press before: not a new one

        public OvlKeyWatch(Action hit) { _hit = hit; _t.Tick += delegate { Tick(); }; _t.Start(); }

        public void Set(int mods, int vk) { if (mods == _mods && vk == _vk) return; _mods = mods; _vk = vk; _was = true; }

        private static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        private void Tick()
        {
            // Exactly these keys, as with a registered one.
            bool now = Down(_vk) && ((Down(0x12) ? 1 : 0) | (Down(0x11) ? 2 : 0) | (Down(0x10) ? 4 : 0) | (Down(0x5B) || Down(0x5C) ? 8 : 0)) == _mods;
            bool hit = now && !_was;
            _was = now;
            if (hit) _hit();
        }

        public void Dispose() { _t.Dispose(); }
    }
}
