using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// How big the lab draws itself. Normally the scale Windows uses on the screen the lab is on (300 % on many 4K TVs); it follows
    /// when the window moves to another screen or that scale changes (LabForm.FollowScreen).
    /// A big scale leaves few "96-dpi pixels" (4K at 300 % = 1280x720), less than the Advanced view needs: then the lab
    /// takes the biggest scale at which its windows still fit, instead of running off the screen.
    /// Everything that depends on the scale goes through here: K for sizes, F for fonts, Dims for WinForms' own scaling.
    /// </summary>
    internal static class UiScale
    {
        // What the Advanced view needs at least, in 96-dpi pixels without the window frame (LabForm.CaptureFit's minimum,
        // with the power limit row and scan results on screen).
        private const int NeedW = 1240, NeedH = 828;
        private const float Smallest = 0.8f;   // text below this is unreadable: small old screens use the Simple view

        /// <summary>Screen pixels per 96-dpi pixel, as the lab draws (1.25 = 125 %).</summary>
        public static float K { get; private set; }
        private static readonly float _sysK;       // the scale WinForms gives fonts in points (the main screen's, fixed at start)
        private static readonly Rectangle _area;   // debug: --uiscreen
        private static readonly bool _fixed;       // debug: --uiscale / --uiscreen, no following

        static UiScale()
        {
            K = _sysK = 1f;
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) _sysK = Math.Max(0.5f, g.DpiX / 96f);
                Screen scr = Screen.FromPoint(Control.MousePosition);   // where StartPosition.CenterScreen puts the window
                float want = ScaleOf(scr);
                Rectangle wa = scr.WorkingArea;
                // debug, for pictures of other screens: --uiscale 200 (percent) --uiscreen 2560x1344 (free area, pixels)
                string[] args = Environment.GetCommandLineArgs();
                int i = Array.IndexOf(args, "--uiscale"), v;
                if (i > 0 && i + 1 < args.Length && Inv.TryInt(args[i + 1], out v) && v >= 50 && v <= 500) want = v / 100f;
                i = Array.IndexOf(args, "--uiscreen");
                if (i > 0 && i + 1 < args.Length)
                {
                    string[] p = args[i + 1].Split('x'); int w, h;
                    if (p.Length == 2 && Inv.TryInt(p[0], out w) && Inv.TryInt(p[1], out h) && w > 0 && h > 0) wa = _area = new Rectangle(wa.X, wa.Y, w, h);
                }
                _fixed = Array.IndexOf(args, "--uiscale") > 0 || i > 0;
                K = Fit(want, wa.Width, wa.Height - Frame);
            }
            catch { K = _sysK; }
        }

        /// <summary>The scale the lab should have on that screen.</summary>
        public static float For(Screen s) { return _fixed ? K : Fit(ScaleOf(s), s.WorkingArea.Width, s.WorkingArea.Height - Frame); }

        /// <summary>Only LabForm.Rescale: what is on screen already has to follow.</summary>
        internal static void Set(float k) { K = k; }

        internal static float Fit(float want, int w, int h)
        {
            return Math.Min(want, Math.Max(Smallest, Math.Min(w / (float)NeedW, h / (float)NeedH)));
        }

        /// <summary>Title bar plus the frame, in pixels.</summary>
        private static int Frame { get { return SystemInformation.CaptionHeight + 2 * SystemInformation.FrameBorderSize.Height; } }

        /// <summary>The scale of that screen (screens can differ: a 125 % monitor and a 300 % TV).</summary>
        private static float ScaleOf(Screen s) { return ScaleAt(s.Bounds); }

        /// <summary>The scale Windows uses now on the screen under the middle of b (screen pixels).</summary>
        public static float ScaleAt(Rectangle b)
        {
            try
            {
                uint x, y;
                IntPtr m = MonitorFromPoint(new POINT { X = b.X + b.Width / 2, Y = b.Y + b.Height / 2 }, 2);
                if (GetDpiForMonitor(m, 0, out x, out y) == 0 && x > 0) return x / 96f;
            }
            catch { }
            return _sysK;
        }

        /// <summary>A font for the lab's scale (WinForms alone would size it for the main screen's).</summary>
        public static Font F(string name, float points, FontStyle style = FontStyle.Regular) { return new Font(name, points * K / _sysK, style); }

        /// <summary>A font made by F at the scale "was", for the scale of now. From its designed size: a hair over 12 pixels would be drawn as 13.</summary>
        public static Font Again(Font f, float was) { return F(f.FontFamily.Name, (float)Math.Round(f.SizeInPoints * _sysK / was, 1), f.Style); }

        /// <summary>For Form.AutoScaleDimensions with AutoScaleMode.Dpi: makes WinForms scale a 96-dpi layout by exactly K.</summary>
        public static SizeF Dims { get { return new SizeF(96f * _sysK / K, 96f * _sysK / K); } }

        /// <summary>The part of the control's screen that windows may use (without the taskbar).</summary>
        public static Rectangle Area(Control c) { return _area.Width > 0 ? _area : Screen.FromControl(c).WorkingArea; }

        public static int S(int v) { return (int)Math.Round(v * K); }

        /// <summary>Keeps a small window on the screen: moved inside, and with a scroll bar when it is taller than the screen.</summary>
        public static void KeepOnScreen(Form f)
        {
            Rectangle wa = Area(f);
            if (f.Height > wa.Height)
            {
                int w = f.Width + SystemInformation.VerticalScrollBarWidth;
                f.AutoSize = false; f.AutoScroll = true;
                f.Size = new Size(Math.Min(w, wa.Width), wa.Height);
            }
            f.Location = new Point(Math.Max(wa.Left, Math.Min(f.Left, wa.Right - f.Width)), Math.Max(wa.Top, Math.Min(f.Top, wa.Bottom - f.Height)));
        }

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    }
}
