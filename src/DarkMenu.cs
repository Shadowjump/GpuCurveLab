using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>A pop-up menu in the lab's look: dark card, round corners, red on the row under the mouse, a grey note at the right.</summary>
    internal sealed class DarkMenu : ContextMenuStrip
    {
        private static readonly Color Back = Color.FromArgb(30, 34, 43), Edge = Color.FromArgb(60, 66, 82), Txt = Color.FromArgb(236, 238, 242), Dim = Color.FromArgb(152, 158, 171), Accent = Color.FromArgb(225, 29, 72);
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        public DarkMenu()
        {
            ShowImageMargin = false; BackColor = Back; ForeColor = Txt; Renderer = new Look(); Scaled();
        }
        private float _k;
        /// <summary>Everything that depends on the lab's scale: again when that changed since the last time.</summary>
        private void Scaled()
        {
            _k = UiScale.K; Font = UiScale.F("Segoe UI", 10f); Padding = new Padding(UiScale.S(5));
            foreach (ToolStripItem i in Items) Scaled(i);
        }
        private static void Scaled(ToolStripItem i)
        {
            if (i is ToolStripMenuItem) i.Padding = new Padding(0, UiScale.S(6), 0, UiScale.S(6)); else i.Margin = new Padding(UiScale.S(5), UiScale.S(4), 0, UiScale.S(5));
        }
        protected override void OnOpening(System.ComponentModel.CancelEventArgs e) { if (_k != UiScale.K) Scaled(); base.OnOpening(e); }
        /// <summary>A grey line that cannot be clicked.</summary>
        public void Head(string text) { var i = new ToolStripLabel(text) { ForeColor = Dim }; Scaled(i); Items.Add(i); }
        public void Add(string text, string note, Action click)
        {
            var i = new ToolStripMenuItem(text) { ForeColor = Txt }; Scaled(i);
            if (note != null) i.ShortcutKeyDisplayString = note;
            i.Click += delegate { click(); }; Items.Add(i);
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2, edge = ColorTranslator.ToWin32(Edge); DwmSetWindowAttribute(Handle, 33, ref round, 4); DwmSetWindowAttribute(Handle, 34, ref edge, 4); } catch { }   // Windows 11; older ones keep square corners
        }

        private sealed class Look : ToolStripRenderer
        {
            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { using (var b = new SolidBrush(Back)) e.Graphics.FillRectangle(b, e.AffectedBounds); }
            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                if (Environment.OSVersion.Version.Build < 22000) using (var p = new Pen(Edge)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected || !e.Item.Enabled) return;
                Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; int d = UiScale.S(10), x = UiScale.S(5); var r = new Rectangle(x, 0, e.Item.Width - 2 * x - 1, e.Item.Height - 1);
                using (var p = new GraphicsPath()) using (var b = new SolidBrush(Accent))
                {
                    p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); g.FillPath(b, p);
                }
            }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                var m = e.Item as ToolStripMenuItem; bool note = m != null && m.ShortcutKeyDisplayString != null && e.Text == m.ShortcutKeyDisplayString;
                e.TextColor = m == null || (note && !e.Item.Selected) ? Dim : Color.White;
                if (m != null) { Rectangle r = e.TextRectangle; e.TextRectangle = new Rectangle(note ? m.Width - UiScale.S(15) - r.Width : r.X + UiScale.S(6), 0, r.Width, m.Height); e.TextFormat |= TextFormatFlags.VerticalCenter; }   // Windows puts it at the top of a tall row
                base.OnRenderItemText(e);
            }
        }
    }
}
