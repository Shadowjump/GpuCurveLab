using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>The app's icon, drawn in code: a rising V/F curve with a flat top on a dark tile. The exe file's own icon, src/app.ico, is
    /// this drawing in every size; after a change here run tests/make-icon.ps1 and build again.</summary>
    internal static class AppIcon
    {
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

        public static Icon Make(int size)
        {
            using (Bitmap bmp = Draw(size))
            {
                IntPtr h = bmp.GetHicon();
                try { using (Icon tmp = Icon.FromHandle(h)) return (Icon)tmp.Clone(); }
                finally { DestroyIcon(h); }
            }
        }

        private static Bitmap Draw(int size)
        {
            var bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float s = size / 32f;
                using (var path = Rounded(new RectangleF(1 * s, 1 * s, 30 * s, 30 * s), 7 * s))
                using (var bg = new SolidBrush(Color.FromArgb(28, 28, 34)))
                    g.FillPath(bg, path);
                var pts = new[] { new PointF(6 * s, 25 * s), new PointF(12 * s, 22 * s), new PointF(17 * s, 15 * s), new PointF(20 * s, 10 * s), new PointF(26 * s, 10 * s) };
                using (var pen = new Pen(Color.FromArgb(225, 29, 72), Math.Max(2f, 3.2f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(pen, pts);
                using (var dot = new SolidBrush(Color.FromArgb(34, 197, 94)))
                    g.FillEllipse(dot, 18 * s, 6.5f * s, 5 * s, 5 * s);
            }
            return bmp;
        }

        private static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
    }

    /// <summary>
    /// Minimize → the window hides into the notification area (tray). Click the icon (or Open) to bring it back; Exit closes
    /// the app the normal way (a running scan stops cleanly first). The applied curve never needs the window: it lives in
    /// the driver, and the startup task puts it back after a reboot / sleep.
    /// </summary>
    internal sealed class Tray : IDisposable
    {
        private readonly Form _form;
        private readonly NotifyIcon _icon;
        private bool _hinted;
        public event Action Restored;

        public Tray(Form form, Icon icon)
        {
            _form = form;
            var menu = new DarkMenu();
            menu.Add("Open", null, delegate { Restore(); });
            menu.Add("Exit", null, delegate { Restore(); _form.Close(); });
            _icon = new NotifyIcon { Icon = icon, Text = LabPaths.AppName, ContextMenuStrip = menu, Visible = false };
            _icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Restore(); };
            _icon.BalloonTipClicked += delegate { Restore(); };
            _form.Resize += delegate
            {
                if (_form.WindowState != FormWindowState.Minimized || !_form.Visible) return;
                _icon.Visible = true;
                _form.Hide();
                if (!_hinted)
                {
                    _hinted = true;
                    _icon.ShowBalloonTip(4000, LabPaths.AppName, "The window is here. (Applied settings never need it open: they stay in the driver.)", ToolTipIcon.None);
                }
            };
        }

        public bool Hidden { get { return _icon.Visible && !_form.Visible; } }

        /// <summary>Opened by Windows at sign-in: straight to the tray, without the hint.</summary>
        public void Start() { _hinted = true; _icon.Visible = true; _form.Hide(); }

        public void Restore()
        {
            if (_form.IsDisposed) return;
            _form.Show();
            if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
            _form.Activate();
            _icon.Visible = false;
            var h = Restored; if (h != null) h();
        }

        /// <summary>Hover text: a status line (Windows allows 63 characters).</summary>
        public void SetText(string s)
        {
            s = string.IsNullOrEmpty(s) ? LabPaths.AppName : s;
            if (s.Length > 63) s = s.Substring(0, 62) + "…";
            if (_icon.Text != s) _icon.Text = s;
        }

        /// <summary>A notification, only while the window is hidden in the tray (otherwise the window already shows it).</summary>
        public void Note(string title, string text)
        {
            if (!Hidden) return;
            if (string.IsNullOrEmpty(text)) text = title;
            if (text.Length > 240) text = text.Substring(0, 239) + "…";
            _icon.ShowBalloonTip(8000, title, text, ToolTipIcon.Info);
        }

        public void Dispose()
        {
            _icon.Visible = false;
            ContextMenuStrip m = _icon.ContextMenuStrip; _icon.ContextMenuStrip = null;
            _icon.Dispose();
            if (m != null) m.Dispose();   // not disposed with the icon (audit F-31)
        }
    }
}
