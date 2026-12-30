// The game overlay. Without arguments: its settings, item order and rows (reads and writes only a temp folder).
// --live <empty data folder> <picture> --dryscan --noupdate: opens the lab, minimizes it to the tray, and a second process draws
// 3D frames in front for 20 s; what does the overlay show? Presses the overlay's hotkey. Reads the GPU, changes nothing on it. Needs administrator rights and an NVIDIA GPU.
// --rules: M-Helper's overlay and shortcut win over the lab's (15 s; presses Ctrl+Shift+Alt+F11 / F12, needs administrator rights).
// --sensor: the CPU temperature and watts from every source, for 10 s (needs administrator rights and a build with the PawnIO modules).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GpuLab
{
    internal static class OverlayCheck
    {
        private static int _bad;
        private static void Is(string what, object got, object want)
        {
            bool ok = Equals(got, want); if (!ok) _bad++;
            Console.WriteLine("  {0} {1}: {2}{3}", ok ? "ok " : "BAD", what, got, ok ? "" : "  (expected " + want + ")");
        }
        private static string Text(List<List<OvlSeg>> rows) { return string.Join(" / ", rows.Select(r => string.Join(" ", r.Select(s => s.Text).ToArray())).ToArray()); }

        private static void Pure()
        {
            string root = Path.Combine(Path.GetTempPath(), "GpuCurveLab-ovl-" + Guid.NewGuid().ToString("N"));
            LabPaths.Root = root;
            try
            {
                var st = new OvlStore(); OvlConfig c = OvlConfig.Read(st);
                Is("off until ticked", c.Enabled || c.Hotkey, false);
                Is("lists match", OvlConfig.ItemNames.Length == OvlConfig.ItemCount && OvlConfig.ItemTitles.Length == OvlConfig.ItemCount, true);
                Is("every item in one row", Enumerable.Range(0, OvlConfig.ItemCount).All(i => c.Order.Count(r => r.Contains(i)) == 1 && OvlConfig.RowOf(i) >= 0), true);
                Is("order: unknown, foreign, repeated and missing names", OvlConfig.OrderText(OvlConfig.ParseOrder("Vram,CpuPower,x,Vram,GpuVolt", OvlConfig.RowGpu)), "Vram,GpuVolt,GpuTemp,GpuPower,GpuUsage,GpuClock");
                st.Set("enabled", true); st.Set("fontsize", 99); st.Set("position", "right"); st.Set("hotkeyvk", 9999); st.Set(OvlConfig.RowColorKey(1), "zz0000"); st.Set(OvlConfig.RowColorKey(0), "FF8000"); st.Set(OvlConfig.OrderKey(1), "GpuVolt");
                Is("saved", st.Save(), null);
                c = OvlConfig.Read(new OvlStore());
                Is("read back", c.Enabled && c.Right && c.Order[1][0] == OvlConfig.GpuVolt && c.RowColor[0].G == 128, true);
                Is("bad values fall back", c.FontPt + " " + c.HotkeyVk + " " + OvlConfig.ToHex(c.RowColor[1]), "24 " + OvlConfig.DefaultHotkeyVk + " 34D399");
                c = OvlConfig.Read(new OvlStore()); c.Order[1] = OvlConfig.ParseOrder(null, 1);
                var s = new OvlSnapshot { CpuTempC = 71, CpuPercent = 36.6, Fps = 59.7, Api = "DX11" };
                OverlayService.AddGpu(s, new Sample { TempC = 60, PowerW = 99.6, CoreMhz = 2100, VoltageMv = 0 });
                Is("rows, no value = left out", Text(OverlayService.Compose(c, s)), "CPU 71 °C 37 % / GPU 60 °C 100 W / DX11 60 FPS");
                c.ShowApi = false; for (int i = 0; i < OvlConfig.ItemCount; i++) c.On[i] = i == OvlConfig.Fps;
                Is("one item", Text(OverlayService.Compose(c, s)), "FPS 60 FPS");
                Is("text scale: 4K at 300 %, laptop, 1080p on that TV, small window", string.Join(" ", new[] { OvlWindow.Cap(3f, 2160), OvlWindow.Cap(1.25f, 1600), OvlWindow.Cap(3f, 1080), OvlWindow.Cap(1.25f, 480) }.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray()), "3 1.25 1.8 1");
                Is("hotkey text", OvlConfig.HotkeyText(OvlConfig.DefaultHotkeyMods, OvlConfig.DefaultHotkeyVk), "Ctrl+Shift+Alt+G");
                // M-Helper 1.0.56: Overlay.cs, DefaultOrder and Read.
                c = OvlConfig.Read(new OvlStore()); foreach (int r in Enumerable.Range(0, OvlConfig.RowCount)) c.Order[r] = OvlConfig.ParseOrder(null, r);
                Is("order as in M-Helper", string.Join("|", c.Order.Select(o => OvlConfig.OrderText(o)).ToArray()), "CpuTemp,CpuPower,CpuUsage,CpuClock|GpuTemp,GpuPower,GpuUsage,Vram,GpuClock,GpuVolt|RamUsed,RamLoad|Fps,FpsAvg");
                Is("on at first as in M-Helper", OvlConfig.OrderText(Enumerable.Range(0, OvlConfig.ItemCount).Where(i => c.On[i]).ToArray()), "CpuTemp,CpuPower,CpuUsage,GpuTemp,GpuPower,Vram,Fps");
                Is("AMD sensor (read on a 9955HX)", OvlCpuSensor.AmdTemp(0x6F9B0000), 62.5);
                Is("Intel sensor", OvlCpuSensor.IntelTemp(0x88410000, 0x640000), 35.0);
                Is("Intel sensor, not valid", OvlCpuSensor.IntelTemp(0x08410000, 0x640000), null);
                Is("first Ryzens", OvlCpuSensor.TctlOffset("AMD Ryzen 7 1800X Eight-Core Processor") + OvlCpuSensor.TctlOffset("AMD Ryzen 9 9955HX 16-Core Processor"), 20.0);
                Func<bool, string, string> mh = (run, ini) => { OvlMHelper m = OvlMHelper.Parse(ini == null ? null : ini.Split('|'), run); return m.OverlayOn + " " + (m.HasHotkey ? OvlConfig.HotkeyText(m.Mods, m.Vk) : "-"); };
                Is("M-Helper: overlay on, own shortcut", mh(true, "Ovl.Enabled=True|Ovl.Hotkey=True|Ovl.HotkeyMods=7|Ovl.HotkeyVk=84"), "True Ctrl+Shift+Alt+T");
                Is("M-Helper: closed", mh(false, "Ovl.Enabled=True|Ovl.Hotkey=True"), "False Ctrl+Shift+Alt+O");
                Is("M-Helper: overlay part switched off", mh(true, "Cat.Overlay=False|Ovl.Enabled=True"), "False -");
                Is("M-Helper: none", mh(false, null), "False -");
                Func<string, string> api = m => OvlApiDetector.Decide(m.Split(' '), true);
                Is("api", api("d3d12core.dll") + "|" + api("d3d11.dll d3d12.dll") + "|" + api("vulkan-1.dll d3d11.dll") + "|" + api("d3d12core.dll d3d11.dll") + "|" + api("d3d9.dll") + "|" + api("opengl32.dll"), "DX12|DX11|Vulkan||DX9|OpenGL");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string title);
        private static void Hotkey()
        {
            foreach (byte k in new byte[] { 0x11, 0x10, 0x12, 0x47 }) keybd_event(k, 0, 0, UIntPtr.Zero);
            foreach (byte k in new byte[] { 0x47, 0x12, 0x10, 0x11 }) keybd_event(k, 0, 2, UIntPtr.Zero);
        }
        private static uint Front() { uint p; GetWindowThreadProcessId(GetForegroundWindow(), out p); return p; }

        [StructLayout(LayoutKind.Sequential)] private struct PFD { public ushort Size, Version; public uint Flags; public byte Type, Color; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 30)] public byte[] Rest; }
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("gdi32.dll")] private static extern int ChoosePixelFormat(IntPtr dc, ref PFD p);
        [DllImport("gdi32.dll")] private static extern bool SetPixelFormat(IntPtr dc, int f, ref PFD p);
        [DllImport("gdi32.dll")] private static extern bool SwapBuffers(IntPtr dc);
        [DllImport("opengl32.dll")] private static extern IntPtr wglCreateContext(IntPtr dc);
        [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
        [DllImport("opengl32.dll")] private static extern void glClearColor(float r, float g, float b, float a);
        [DllImport("opengl32.dll")] private static extern void glClear(uint mask);

        /// <summary>The "game": an OpenGL window in its own process that draws up to 50 frames a second and says how many it was.</summary>
        private static int Game(int seconds)
        {
            var f = new Form { Text = "OverlayCheck game", ClientSize = new Size(1280, 720), StartPosition = FormStartPosition.CenterScreen };
            f.Show();
            IntPtr dc = GetDC(f.Handle); var p = new PFD { Size = 40, Version = 1, Flags = 0x25, Color = 32, Rest = new byte[30] };
            SetPixelFormat(dc, ChoosePixelFormat(dc, ref p), ref p); wglMakeCurrent(dc, wglCreateContext(dc));
            var w = Stopwatch.StartNew(); int n = 0; double next = 0;
            var other = new System.Threading.Mutex(true, @"Global\GpuCurveLab.Overlay");   // at first also "another lab window" that has the overlay
            while (w.Elapsed.TotalSeconds < seconds && !f.IsDisposed)
            {
                Application.DoEvents();
                float c = 0.3f + 0.2f * (float)Math.Sin(w.Elapsed.TotalSeconds);
                glClearColor(c, 0.4f, 0.5f, 1); glClear(0x4000); SwapBuffers(dc); n++;
                if (other != null && w.Elapsed.TotalSeconds > 3) { other.ReleaseMutex(); other.Dispose(); other = null; }
                double now = w.Elapsed.TotalMilliseconds; next = Math.Max(next + 20, now); if (next - now >= 1) System.Threading.Thread.Sleep((int)(next - now));
            }
            Console.WriteLine("  --  the game drew " + (n / w.Elapsed.TotalSeconds).ToString("F1") + " frames a second");
            return 0;
        }

        private static void Live(string data, string picture)
        {
            LabPaths.Root = data; OvlMHelper.Look = () => new OvlMHelper();   // this PC's M-Helper must not decide
            var st = new OvlStore(); st.Set("enabled", true); st.Set("position", "right"); st.Set("interval", 500); st.Set("hotkey", true);
            for (int i = 0; i < OvlConfig.ItemCount; i++) st.Set(OvlConfig.OnKey(i), true);
            st.Save();   // read again when the other lab window has closed
            var lab = new LabForm();
            Func<OverlayService> ovl = () => (OverlayService)typeof(LabForm).GetField("_overlay", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(lab);
            using (Process game = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--game 24") { UseShellExecute = false }))
            {
                var shown = new List<string>(); string waiting = null, status = null, hidden = null, back = null, away = null; int n = 0; bool tray = false;
                var other = new Form { Text = "OverlayCheck other", Size = new Size(500, 400), ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(0, 0) };
                Func<bool> front = () => Front() == (uint)game.Id;
                Func<string> text = () => front() ? ovl().LastText : "(the game is not in front)";
                var t = new Timer { Interval = 500 };
                t.Tick += delegate
                {
                    n++;
                    if (n == 2) lab.Show();   // the game process holds the overlay for its first 3 s
                    if (n == 3) { waiting = ovl().Status; lab.WindowState = FormWindowState.Minimized; }
                    if (n > 3 && n < 40 && !front())
                    {
                        IntPtr w = FindWindow(null, "OverlayCheck game");
                        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);   // a key press lets this process change the front window
                        if (w != IntPtr.Zero) SetForegroundWindow(w);
                    }
                    if (n > 18 && n < 26) shown.Add(text());
                    if (n == 24)
                    {
                        tray = !lab.Visible; status = ovl().Status;
                        Rectangle b = Screen.PrimaryScreen.Bounds;
                        using (var bm = new Bitmap(b.Width, b.Height)) { using (Graphics g = Graphics.FromImage(bm)) g.CopyFromScreen(b.Location, Point.Empty, b.Size); bm.Save(picture, ImageFormat.Png); }
                    }
                    if (n == 26) Hotkey();
                    if (n == 30) { hidden = text(); Hotkey(); }
                    if (n == 39) back = text();
                    if (n == 40) { other.Show(); keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero); SetForegroundWindow(other.Handle); }
                    if (n == 43) { away = front() ? "(the game is still in front)" : ovl().LastText; t.Stop(); Application.ExitThread(); }
                };
                t.Start(); Application.Run();
                foreach (string l in shown) Console.WriteLine("  --  " + l);
                string[] seen = shown.Where(l => l.Contains("OpenGL") && l.Contains("mV") && l.Contains("GB")).ToArray();
                int[] fps = seen.Select(l => int.Parse(System.Text.RegularExpressions.Regex.Match(l, @"(\d+) FPS").Groups[1].Value)).ToArray();
                Is("another lab window has it", waiting, "The overlay runs in another open window of the lab.");
                Is("status after that window closed", status, "");
                Is("lab in the tray", tray, true);
                Is("numbers while the game is in front", seen.Length > 0, true);
                Is("FPS as drawn (50)", fps.Length > 0 && fps.All(v => v >= 47 && v <= 53), true);
                Is("hotkey hides it", hidden, "");
                Is("hotkey shows it again", back != null && back.Contains("FPS"), true);
                if (back != null && !back.Contains("FPS")) Console.WriteLine("  --  shown then: " + back);
                Is("nothing once another window is in front", away, "");
                lab.Close(); other.Dispose();
                try { if (!game.WaitForExit(8000)) game.Kill(); } catch { }
            }
        }

        /// <summary>The running overlay against every state of M-Helper, without a game: is it running?</summary>
        private static void Rules()
        {
            LabPaths.Root = Path.Combine(Path.GetTempPath(), "GpuCurveLab-ovl-rules");
            OvlMHelper real = OvlMHelper.Look(), mh = new OvlMHelper(); OvlMHelper.Look = () => mh;
            Console.WriteLine("  --  this PC: M-Helper's overlay on: " + real.OverlayOn + ", its shortcut: " + (real.HasHotkey ? OvlConfig.HotkeyText(real.Mods, real.Vk) : "none"));
            var st = new OvlStore(); st.Set("enabled", true); st.Set("hotkey", true); st.Set("hotkeyvk", 0x7B);
            var o = new OverlayService(st, () => null, () => 0, false);
            var f = typeof(OverlayService).GetField("_running", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Func<bool> on = () => (bool)f.GetValue(o);
            Action<int> wait = ms => { var w = Stopwatch.StartNew(); while (w.ElapsedMilliseconds < ms) { Application.DoEvents(); System.Threading.Thread.Sleep(10); } };
            Action<byte> press = vk => { byte[] k = { 0x11, 0x10, 0x12, vk }; foreach (byte b in k) keybd_event(b, 0, 0, UIntPtr.Zero); wait(120); foreach (byte b in k.Reverse()) keybd_event(b, 0, 2, UIntPtr.Zero); wait(300); };
            using (new Control()) { }   // the message loop's context
            System.Threading.SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            o.ApplySettings();
            Is("no M-Helper: runs", on(), true);
            press(0x7B); Is("own shortcut hides", on(), false); press(0x7B); Is("own shortcut shows", on(), true);
            mh = new OvlMHelper { HasHotkey = true, Mods = 7, Vk = 0x7A }; wait(2300);
            press(0x7B); Is("M-Helper has a shortcut: the own one does nothing", on(), true);
            press(0x7A); Is("M-Helper's shortcut hides", on(), false); press(0x7A); Is("M-Helper's shortcut shows", on(), true);
            using (var other = new OvlHotkeyWindow(null)) Is("M-Helper can still register it", other.Register(7, 0x7A), true);
            press(0x7A); mh = new OvlMHelper { OverlayOn = true, HasHotkey = true, Mods = 7, Vk = 0x7A }; wait(2300);
            Is("M-Helper's overlay on: this one stays off", on(), false); Is("status", o.Status, "M-Helper's overlay is on, so this one stays off.");
            press(0x7A); Is("and its shortcut does not bring it back", on(), false);
            mh = new OvlMHelper { HasHotkey = true, Mods = 7, Vk = 0x7A }; wait(2300);
            Is("M-Helper closed: runs again", on(), true); Is("no status", o.Status, "");
            o.Dispose();
        }

        private static int Sensor()
        {
            var pick = new OvlCpuSensor(); var own = new OvlCpuSensor(); var win = new OvlCpuMeter();
            var pawn = typeof(OvlCpuSensor).GetMethod("PawnTemp", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            for (int i = 0; i < 10; i++)
            {
                var w = Stopwatch.StartNew(); int? t = pick.TempC(); double ms = w.Elapsed.TotalMilliseconds;
                double? p = (double?)pawn.Invoke(own, null), iw = own.IntelWatts(); win.Read();
                Console.WriteLine("  --  shown {0} C from the {1} ({2:F0} ms) | CPU sensor {3} C | watts: Windows {4:F1}, Intel counter {5:F1} {6}", t, pick.Source, ms, p, win.PowerW, iw, pick.Problem + own.Problem);
                System.Threading.Thread.Sleep(1000);
            }
            pick.Dispose(); own.Dispose(); win.Close();
            return 0;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 2 && args[0] == "--game") return Game(int.Parse(args[1]));
            if (args.Length == 1 && args[0] == "--sensor") return Sensor();
            if (args.Length >= 3 && args[0] == "--live") Live(args[1], args[2]); else if (args.Length == 1 && args[0] == "--rules") Rules(); else Pure();
            Console.WriteLine(_bad == 0 ? "OVERLAY OK" : "OVERLAY FAILED");
            return _bad == 0 ? 0 : 1;
        }
    }
}
