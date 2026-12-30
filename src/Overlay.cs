using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace GpuLab
{
    // The game overlay, ported from M-Helper 1.0.56 (same author; only its in-game overlay, not the floating desktop one).
    // Same items, order and defaults. Its settings window: LabForm.Overlay.cs. Its data: OverlayStats.cs, OverlayCpu.cs
    // (temperature) and the lab's own GPU readings.

    /// <summary>overlay.txt (key=value) in the data folder: the overlay's settings. Missing key = the default.</summary>
    internal sealed class OvlStore
    {
        private readonly Dictionary<string, string> _v = new Dictionary<string, string>();
        private static string FilePath { get { return Path.Combine(LabPaths.Dir, "overlay.txt"); } }

        public OvlStore() { Load(); }

        public void Load()
        {
            try
            {
                string[] lines = LabPaths.ReadLinesShared(FilePath);
                _v.Clear();
                if (lines == null) return;
                foreach (string l in lines)
                {
                    int i = l.IndexOf('=');
                    if (i > 0) _v[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
                }
            }
            catch { }
        }

        public string Get(string key) { string s; return _v.TryGetValue(key, out s) ? s : null; }

        public int GetInt(string key, int fallback)
        {
            int v;
            return int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        public bool GetBool(string key, bool fallback) { return GetInt(key, fallback ? 1 : 0) == 1; }

        /// <summary>null = back to the default.</summary>
        public void Set(string key, string value) { if (value == null) _v.Remove(key); else _v[key] = value; }
        public void Set(string key, int value) { Set(key, value.ToString(CultureInfo.InvariantCulture)); }
        public void Set(string key, bool value) { Set(key, value ? 1 : 0); }

        /// <summary>Null = saved, else why not.</summary>
        public string Save()
        {
            try
            {
                var keys = new List<string>(_v.Keys); keys.Sort(StringComparer.Ordinal);
                var sb = new StringBuilder();
                foreach (string k in keys) sb.Append(k).Append('=').Append(_v[k]).Append("\r\n");
                LabPaths.WriteAtomic(FilePath, sb.ToString());
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }
    }

    // Keys: enabled, hotkey, hotkeymods, hotkeyvk, position (left|right), interval (500|1000 ms), opacity (0-80 %), font,
    // fontsize (9-24), showapi, peritem, on<Item>, order<Row> (item names, left to right), col<Row> / col<Item> (RRGGBB).
    internal sealed class OvlConfig
    {
        public const int CpuTemp = 0, CpuPower = 1, CpuUsage = 2, CpuClock = 3, GpuTemp = 4, GpuPower = 5, GpuUsage = 6, Vram = 7, GpuClock = 8, GpuVolt = 9,
            RamUsed = 10, RamLoad = 11, Fps = 12, FpsAvg = 13, ItemCount = 14;
        public static readonly string[] ItemNames = { "CpuTemp", "CpuPower", "CpuUsage", "CpuClock", "GpuTemp", "GpuPower", "GpuUsage", "Vram", "GpuClock", "GpuVolt", "RamUsed", "RamLoad", "Fps", "FpsAvg" };
        public static readonly string[] ItemTitles = { "CPU temp", "CPU power", "CPU usage", "CPU clock", "GPU temp", "GPU power", "GPU usage", "VRAM used", "GPU clock", "GPU voltage", "RAM used", "RAM load", "FPS", "Average FPS" };
        // On at first, as in M-Helper.
        private static readonly bool[] DefaultOn = { true, true, true, false, true, true, false, true, false, false, false, false, true, false };

        public const int RowCount = 4, RowCpu = 0, RowGpu = 1, RowRam = 2, RowFps = 3;   // top to bottom
        public static readonly string[] RowNames = { "CPU", "GPU", "RAM", "FPS" };
        private static readonly int[][] DefaultOrder =
        {
            new[] { CpuTemp, CpuPower, CpuUsage, CpuClock }, new[] { GpuTemp, GpuPower, GpuUsage, Vram, GpuClock, GpuVolt }, new[] { RamUsed, RamLoad }, new[] { Fps, FpsAvg }
        };
        private static readonly Color[] DefaultRowColor = { Color.FromArgb(96, 165, 250), Color.FromArgb(52, 211, 153), Color.FromArgb(192, 132, 252), Color.FromArgb(251, 191, 36) };

        // Win32 MOD_* bits (Alt 1, Ctrl 2, Shift 4, Win 8) + virtual key. Ctrl+Shift+Alt+G: M-Helper's overlay has ...+O.
        public const int DefaultHotkeyMods = 7, DefaultHotkeyVk = 0x47;

        public bool Enabled, Hotkey, Right, PerItem, ShowApi;
        public int HotkeyMods, HotkeyVk, FontPt, Opacity, IntervalMs;
        public string FontKey;
        public readonly bool[] On = new bool[ItemCount];
        public readonly int[][] Order = new int[RowCount][];
        public readonly Color[] RowColor = new Color[RowCount];
        public readonly Color?[] ItemColor = new Color?[ItemCount];

        public static string OrderKey(int row) { return "order" + RowNames[row]; }
        public static string RowColorKey(int row) { return "col" + RowNames[row]; }
        public static string ItemColorKey(int item) { return "col" + ItemNames[item]; }
        public static string OnKey(int item) { return "on" + ItemNames[item]; }
        public static int RowLength(int row) { return DefaultOrder[row].Length; }
        public static int RowOf(int item) { return Array.FindIndex(DefaultOrder, delegate(int[] r) { return Array.IndexOf(r, item) >= 0; }); }
        public static string OrderText(int[] order) { return string.Join(",", Array.ConvertAll(order, delegate(int i) { return ItemNames[i]; })); }
        public static bool IsDefaultOrder(int[] order, int row) { return OrderText(order) == OrderText(DefaultOrder[row]); }

        // Saved names first; unknown, foreign or repeated ones are skipped, items missing from the text (newer version) go last.
        public static int[] ParseOrder(string text, int row)
        {
            var l = new List<int>();
            foreach (string n in (text ?? "").Split(','))
            {
                int i = Array.IndexOf(ItemNames, n.Trim());
                if (i >= 0 && Array.IndexOf(DefaultOrder[row], i) >= 0 && !l.Contains(i)) l.Add(i);
            }
            foreach (int i in DefaultOrder[row]) if (!l.Contains(i)) l.Add(i);
            return l.ToArray();
        }

        // RivaTuner look: the row label takes the row colour, values are white unless the item has its own colour.
        public Color ColorOf(int item) { return PerItem && ItemColor[item].HasValue ? ItemColor[item].Value : Color.White; }

        public static string ToHex(Color c) { return (c.R << 16 | c.G << 8 | c.B).ToString("X6", CultureInfo.InvariantCulture); }

        public static Color? ParseHex(string s)
        {
            int v;
            if (string.IsNullOrEmpty(s) || s.Length != 6 || !int.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out v)) return null;
            return Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255);
        }

        public static OvlConfig Read(OvlStore st)
        {
            var c = new OvlConfig
            {
                Enabled = st.GetBool("enabled", false), Hotkey = st.GetBool("hotkey", false), Right = st.Get("position") == "right",
                PerItem = st.GetBool("peritem", false), ShowApi = st.GetBool("showapi", true),
                FontPt = Math.Max(9, Math.Min(24, st.GetInt("fontsize", 12))), Opacity = Math.Max(0, Math.Min(80, st.GetInt("opacity", 0))),
                IntervalMs = st.GetInt("interval", 1000) <= 500 ? 500 : 1000, FontKey = OvlFonts.Normalize(st.Get("font")),
                HotkeyMods = st.GetInt("hotkeymods", DefaultHotkeyMods), HotkeyVk = st.GetInt("hotkeyvk", DefaultHotkeyVk)
            };
            if (c.HotkeyVk <= 0 || c.HotkeyVk > 255 || (c.HotkeyMods & ~15) != 0) { c.HotkeyMods = DefaultHotkeyMods; c.HotkeyVk = DefaultHotkeyVk; }
            for (int i = 0; i < ItemCount; i++)
            {
                c.On[i] = st.GetBool(OnKey(i), DefaultOn[i]);
                c.ItemColor[i] = ParseHex(st.Get(ItemColorKey(i)));
            }
            for (int r = 0; r < RowCount; r++)
            {
                c.RowColor[r] = ParseHex(st.Get(RowColorKey(r))) ?? DefaultRowColor[r];
                c.Order[r] = ParseOrder(st.Get(OrderKey(r)), r);
            }
            return c;
        }

        public static string HotkeyText(int mods, int vk)
        {
            StringBuilder sb = new StringBuilder();
            if ((mods & 2) != 0) sb.Append("Ctrl+");
            if ((mods & 4) != 0) sb.Append("Shift+");
            if ((mods & 1) != 0) sb.Append("Alt+");
            if ((mods & 8) != 0) sb.Append("Win+");
            Keys k = (Keys)vk;
            string n;
            if (k >= Keys.D0 && k <= Keys.D9) n = ((char)('0' + (k - Keys.D0))).ToString();
            else if (k >= Keys.NumPad0 && k <= Keys.NumPad9) n = "Num " + (k - Keys.NumPad0);
            else
            {
                switch (k)
                {
                    case Keys.Oemtilde: n = "`"; break;
                    case Keys.OemMinus: n = "-"; break;
                    case Keys.Oemplus: n = "="; break;
                    case Keys.OemOpenBrackets: n = "["; break;
                    case Keys.Oem6: n = "]"; break;
                    case Keys.Oem5: n = "\\"; break;
                    case Keys.Oem1: n = ";"; break;
                    case Keys.Oem7: n = "'"; break;
                    case Keys.Oemcomma: n = ","; break;
                    case Keys.OemPeriod: n = "."; break;
                    case Keys.OemQuestion: n = "/"; break;
                    case Keys.Next: n = "PageDown"; break;
                    case Keys.Prior: n = "PageUp"; break;
                    case Keys.Scroll: n = "ScrollLock"; break;
                    default: n = k.ToString(); break;
                }
            }
            return sb.Append(n).ToString();
        }
    }

    // One piece of overlay text. Kind: 0 = row label, 1 = value, 2 = unit (smaller, right after its value).
    internal struct OvlSeg
    {
        public string Text;
        public Color Col;
        public int Kind;
        public OvlSeg(string t, Color c, int kind) { Text = t; Col = c; Kind = kind; }
    }

    // Message-only window that owns the toggle hotkey (exists only while the overlay feature is enabled and the hotkey is on).
    internal sealed class OvlHotkeyWindow : NativeWindow, IDisposable
    {
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
        private const int Id = 0x4F56;
        private readonly Action _onHotkey;
        private bool _registered;

        public OvlHotkeyWindow(Action onHotkey)
        {
            _onHotkey = onHotkey;
            CreateParams cp = new CreateParams();
            cp.Parent = new IntPtr(-3);   // HWND_MESSAGE
            CreateHandle(cp);
        }

        private int _mods = -1, _vk = -1;

        public bool Register(int mods, int vk)
        {
            if (_registered && mods == _mods && vk == _vk) return true;
            if (_registered) { UnregisterHotKey(Handle, Id); _registered = false; }
            _mods = mods; _vk = vk;
            _registered = RegisterHotKey(Handle, Id, (uint)mods | 0x4000, (uint)vk);
            return _registered;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == Id)
            {
                try { if (_onHotkey != null) _onHotkey(); } catch { }
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                if (_registered) { UnregisterHotKey(Handle, Id); _registered = false; }
                DestroyHandle();
            }
        }
    }

    // Layered, click-through, topmost, non-activating window drawn with per-pixel alpha.
    internal sealed class OvlWindow : Form
    {
        private const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcDst, ref Point pDst, ref Size sz, IntPtr hdcSrc, ref Point pSrc, int key, ref BLEND b, int flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [StructLayout(LayoutKind.Sequential)] private struct BLEND { public byte Op, Flags, SrcAlpha, AlphaFormat; }

        private readonly OvlPainter _painter = new OvlPainter();
        private float _scale = 1f;
        private int _maxW;
        private string _lastKey = "";

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public OvlWindow()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
        }

        /// <summary>The Windows scale of the screen the game is on, now (not the main screen's at sign-in: that made it tiny on a 4K TV
        /// next to a laptop). A game in a low resolution leaves less room: there the text stays at the size it has on a 600-line screen.</summary>
        internal static float ScaleFor(Rectangle game) { return Cap(UiScale.ScaleAt(game), game.Height); }
        internal static float Cap(float scale, int height) { return Math.Max(1f, Math.Min(scale, height / 600f)); }

        // New settings: forget the grown width so the text block can shrink again.
        public void ResetLayout() { _maxW = 0; _lastKey = ""; }

        public void HideOverlay()
        {
            if (Visible) Hide();
            _lastKey = "";
        }

        /// <summary>Draws the rows inside area (the game's client area): outlined text, no panel unless a background is set.</summary>
        public void Render(List<List<OvlSeg>> rows, OvlConfig cfg, Rectangle area)
        {
            if (rows.Count == 0 || area.Width < 50 || area.Height < 50) { HideOverlay(); return; }
            float now = ScaleFor(area);
            if (now != _scale) { _scale = now; _maxW = 0; }
            _painter.Scale = _scale;
            using (Bitmap bmp = _painter.Draw(rows, cfg, _maxW))
            {
                int w = bmp.Width, h = bmp.Height;
                _maxW = w;
                int margin = (int)Math.Round(10 * _scale);
                int ox = cfg.Right ? area.Right - w - margin : area.Left + margin;
                int oy = area.Top + margin;
                StringBuilder key = new StringBuilder();
                foreach (List<OvlSeg> row in rows)
                {
                    foreach (OvlSeg sg in row) key.Append(sg.Text).Append('|').Append(sg.Col.ToArgb()).Append(';');
                    key.Append('\n');
                }
                key.Append(w).Append(',').Append(h).Append(',').Append(ox).Append(',').Append(oy).Append(',').Append(cfg.Opacity).Append(',').Append(cfg.FontKey);
                string k = key.ToString();
                if (k == _lastKey && Visible) return;
                _lastKey = k;
                if (!Visible) Show();

                IntPtr scr = GetDC(IntPtr.Zero), mem = IntPtr.Zero, hb = IntPtr.Zero, old = IntPtr.Zero;
                try
                {
                    mem = CreateCompatibleDC(scr);
                    hb = bmp.GetHbitmap(Color.FromArgb(0));
                    old = SelectObject(mem, hb);
                    Point dst = new Point(ox, oy), src = Point.Empty;
                    Size sz = new Size(w, h);
                    BLEND bl = new BLEND { Op = 0, Flags = 0, SrcAlpha = 255, AlphaFormat = 1 };
                    UpdateLayeredWindow(Handle, scr, ref dst, ref sz, mem, ref src, 0, ref bl, 2);
                }
                finally
                {
                    if (old != IntPtr.Zero) SelectObject(mem, old);
                    if (hb != IntPtr.Zero) DeleteObject(hb);
                    if (mem != IntPtr.Zero) DeleteDC(mem);
                    ReleaseDC(IntPtr.Zero, scr);
                }
            }
        }

        internal static GraphicsPath RoundRect(Rectangle r, int rad)
        {
            GraphicsPath p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public void KeepTop()
        {
            if (Visible && IsHandleCreated)
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _painter.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Draws the overlay text into a bitmap: smooth black outline + crisp letters. Used in game and for the preview.</summary>
    internal sealed class OvlPainter : IDisposable
    {
        private Font _font, _small;
        private int _fontPt = -1;
        private float _fontScale;
        private string _fontKey = "";
        public float Scale = 1f;

        private void EnsureFont(int pt, string fontKey)
        {
            if (_font != null && _fontPt == pt && _fontKey == fontKey && _fontScale == Scale) return;
            if (_font != null) _font.Dispose();
            if (_small != null) _small.Dispose();
            _fontPt = pt; _fontKey = fontKey; _fontScale = Scale;
            FontStyle st; float k;
            FontFamily ff = OvlFonts.Family(fontKey, out st, out k);
            float px = pt * Scale * 96f / 72f * k;
            if (ff != null)
            {
                _font = new Font(ff, px, st, GraphicsUnit.Pixel);
                _small = new Font(ff, px * 0.7f, st, GraphicsUnit.Pixel);
                return;
            }
            string fam = PickFamily();
            st = fam == "Segoe UI" ? FontStyle.Bold : FontStyle.Regular;
            _font = new Font(fam, px, st, GraphicsUnit.Pixel);
            _small = new Font(fam, px * 0.7f, st, GraphicsUnit.Pixel);
        }

        // Bahnschrift (Windows 10+, clean DIN-style) or Segoe UI Semibold.
        private static string PickFamily()
        {
            foreach (string n in new[] { "Bahnschrift SemiBold", "Bahnschrift", "Segoe UI Semibold" })
            {
                try { using (FontFamily f = new FontFamily(n)) if (f.IsStyleAvailable(FontStyle.Regular)) return n; } catch { }
            }
            return "Segoe UI";
        }

        private static float Ascent(Font f)
        {
            FontFamily ff = f.FontFamily;
            return f.Size * ff.GetCellAscent(f.Style) / ff.GetEmHeight(f.Style);
        }

        private static float TextW(Graphics g, string t, Font f)
        {
            if (string.IsNullOrEmpty(t)) return 0;
            return g.MeasureString(t, f, PointF.Empty, StringFormat.GenericTypographic).Width;
        }

        private float OutlineW { get { return Math.Max(1f, 0.8f * Scale); } }   // black outline outside the letters, in pixels: 1 up to 125 %, then it grows with the text

        /// <summary>The text block as a premultiplied bitmap, at least minW wide (so it does not jitter as numbers change).</summary>
        public Bitmap Draw(List<List<OvlSeg>> rows, OvlConfig cfg, int minW)
        {
            EnsureFont(cfg.FontPt, cfg.FontKey);
            float big = _font.Size;
            float gap = big * 0.55f, thin = big * 0.12f, lineH = big * 1.22f;
            float aBig = Ascent(_font), aSmall = Ascent(_small);
            int outlinePx = (int)Math.Ceiling(OutlineW);
            int pad = (cfg.Opacity > 0 ? (int)Math.Round(6 * Scale) : 0) + outlinePx + 1;

            // positions: label column, then value+unit groups
            List<List<float>> xs = new List<List<float>>();
            float labelCol = 0, maxRow = 0;
            using (Bitmap mb = new Bitmap(1, 1))
            using (Graphics mg = Graphics.FromImage(mb))
            {
                mg.TextRenderingHint = TextRenderingHint.AntiAlias;
                foreach (List<OvlSeg> row in rows)
                    if (row.Count > 0 && row[0].Kind == 0) labelCol = Math.Max(labelCol, TextW(mg, row[0].Text, _font));
                if (labelCol > 0) labelCol += gap;
                foreach (List<OvlSeg> row in rows)
                {
                    List<float> px = new List<float>();
                    float x = 0;
                    bool first = true;
                    foreach (OvlSeg sg in row)
                    {
                        if (sg.Kind == 0) { px.Add(0); x = labelCol; continue; }
                        if (sg.Kind == 1) { if (!first) x += gap; first = false; }
                        else x += thin;
                        px.Add(x);
                        x += TextW(mg, sg.Text, sg.Kind == 2 ? _small : _font);
                    }
                    xs.Add(px);
                    maxRow = Math.Max(maxRow, x);
                }
            }
            int w = (int)Math.Ceiling(maxRow) + pad * 2;
            w = Math.Max(minW, w);
            int h = (int)Math.Ceiling(rows.Count * lineH) + pad * 2;
            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAlias;
                    if (cfg.Opacity > 0)
                    {
                        int r = (int)Math.Round(6 * Scale);
                        using (GraphicsPath gp = OvlWindow.RoundRect(new Rectangle(0, 0, w - 1, h - 1), r))
                        using (SolidBrush bg = new SolidBrush(Color.FromArgb((int)Math.Round(cfg.Opacity * 2.55), 0, 0, 0)))
                            g.FillPath(bg, gp);
                    }
                    // Smooth outline drawn as text shapes at 3x size (black round-joined stroke) and shrunk with high-quality
                    // filtering; then the letters on top with Windows' pixel-snapped text, so straight edges stay crisp.
                    const int SS = 3;
                    float stroke = OutlineW * SS * 2;   // the stroke is centred on the edge: half of it shows outside
                    using (Bitmap big3 = new Bitmap(w * SS, h * SS, PixelFormat.Format32bppPArgb))
                    {
                        using (Graphics g3 = Graphics.FromImage(big3))
                        using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
                        using (Pen pen = new Pen(Color.Black, stroke) { LineJoin = LineJoin.Round })
                        {
                            g3.Clear(Color.Transparent);
                            g3.SmoothingMode = SmoothingMode.AntiAlias;
                            g3.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            for (int ri = 0; ri < rows.Count; ri++)
                            {
                                float rowTop = pad + ri * lineH;
                                for (int si = 0; si < rows[ri].Count; si++)
                                {
                                    OvlSeg sg = rows[ri][si];
                                    Font f = sg.Kind == 2 ? _small : _font;
                                    float tx = (float)Math.Round(pad + xs[ri][si]);
                                    float ty = (float)Math.Round(rowTop + (sg.Kind == 2 ? aBig - aSmall : 0));
                                    using (GraphicsPath gp = new GraphicsPath())
                                    {
                                        gp.AddString(sg.Text, f.FontFamily, (int)f.Style, f.Size * SS, new PointF(tx * SS, ty * SS), sf);
                                        g3.DrawPath(pen, gp);
                                    }
                                }
                            }
                        }
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        g.DrawImage(big3, new Rectangle(0, 0, w, h), 0, 0, w * SS, h * SS, GraphicsUnit.Pixel);
                    }
                    g.PixelOffsetMode = PixelOffsetMode.Default;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    StringFormat sfx = StringFormat.GenericTypographic;
                    for (int ri = 0; ri < rows.Count; ri++)
                    {
                        float rowTop = pad + ri * lineH;
                        for (int si = 0; si < rows[ri].Count; si++)
                        {
                            OvlSeg sg = rows[ri][si];
                            Font f = sg.Kind == 2 ? _small : _font;
                            float tx = (float)Math.Round(pad + xs[ri][si]);
                            float ty = (float)Math.Round(rowTop + (sg.Kind == 2 ? aBig - aSmall : 0));
                            using (SolidBrush fg = new SolidBrush(sg.Col)) g.DrawString(sg.Text, f, fg, tx, ty, sfx);
                        }
                    }
                }
            }
            return bmp;
        }

        public void Dispose()
        {
            if (_font != null) _font.Dispose();
            if (_small != null) _small.Dispose();
            _font = _small = null;
        }
    }

    /// <summary>Fonts bundled in the exe (SIL Open Font License, see fonts\OFL-*.txt) plus the Windows default.</summary>
    internal static class OvlFonts
    {
        public static readonly string[] Keys = { "Default", "Orbitron", "Tomorrow" };
        public static readonly string[] Titles = { "Default", "Orbitron", "Tomorrow" };   // display only (OverlayForm); Keys stay English
        private static readonly string[] Families = { null, "Orbitron Black", "Tomorrow" };
        private static readonly string[] Files = { null, "Orbitron.ttf", "Tomorrow-Bold.ttf" };
        private static readonly float[] SizeK = { 1f, 0.9f, 1f };   // similar visual size at the same pt
        private static readonly object Lk = new object();
        private static PrivateFontCollection _pfc;
        private static readonly List<IntPtr> Mem = new List<IntPtr>();   // AddMemoryFont needs the bytes to stay put

        public static string Normalize(string key)
        {
            foreach (string k in Keys) if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return k;
            return "Default";
        }

        /// <summary>The bundled family for a key (null = use the Windows default font).</summary>
        public static FontFamily Family(string key, out FontStyle style, out float sizeK)
        {
            style = FontStyle.Regular; sizeK = 1f;
            int i = Array.IndexOf(Keys, Normalize(key));
            if (i <= 0) return null;
            sizeK = SizeK[i];
            lock (Lk)
            {
                if (_pfc == null) Load();
                foreach (FontFamily f in _pfc.Families)
                    if (f.Name == Families[i])
                    {
                        style = f.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : FontStyle.Bold;
                        return f;
                    }
            }
            return null;
        }

        private static void Load()
        {
            _pfc = new PrivateFontCollection();
            var asm = typeof(OvlFonts).Assembly;
            foreach (string file in Files)
            {
                if (file == null) continue;
                try
                {
                    using (System.IO.Stream st = asm.GetManifestResourceStream("GpuLab.Fonts." + file))
                    {
                        if (st == null) continue;
                        byte[] b = new byte[st.Length];
                        int n = 0, r;
                        while (n < b.Length && (r = st.Read(b, n, b.Length - n)) > 0) n += r;
                        IntPtr p = Marshal.AllocCoTaskMem(b.Length);
                        Marshal.Copy(b, 0, p, b.Length);
                        _pfc.AddMemoryFont(p, b.Length);
                        Mem.Add(p);
                    }
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// Runs the overlay: samples in the background, draws on the UI thread, inside the game window and only while the game is
    /// in front. It lives with the lab's window (also while that is in the tray) and ends with it. UI thread only.
    /// </summary>
    internal sealed class OverlayService : IDisposable
    {
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref Point p);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

        public readonly OvlStore Store;
        private readonly bool _preview;          // a --shot preview changes nothing: no drawing, no hotkey, no trace session
        private readonly Func<Sample> _gpu;      // the lab's latest reading (UI thread)
        private readonly Func<double> _vramGb;   // background thread; 0 = no reading
        private OvlConfig _cfg;
        private OvlSampler _sampler;
        private OvlWindow _win;
        private System.Windows.Forms.Timer _timer, _wait, _look;
        private OvlHotkeyWindow _hk;
        private OvlKeyWatch _watch;
        private Mutex _one;
        private bool _visible = true, _running, _disposed;
        private int _tick, _runId;
        private bool _reading, _tickAgain;   // a reading is under way; another one was asked for meanwhile
        private string _hkError = "", _error = "";

        public OverlayService(OvlStore store, Func<Sample> gpu, Func<double> vramGb, bool preview)
        {
            Store = store; _gpu = gpu; _vramGb = vramGb; _preview = preview;
        }

        /// <summary>What M-Helper on this PC says about the overlay; its settings win.</summary>
        public OvlMHelper MHelper = new OvlMHelper();
        /// <summary>M-Helper's side changed (for the open settings window).</summary>
        public Action MHelperChanged;

        /// <summary>Text of the last drawn frame ("" = nothing drawn). For tests.</summary>
        internal string LastText = "";

        /// <summary>Short problem text for the settings window ("" = fine).</summary>
        public string Status
        {
            get
            {
                if (_error.Length > 0) return _error;
                if (_cfg != null && _cfg.Enabled && MHelper.OverlayOn) return "M-Helper's overlay is on, so this one stays off.";
                if (_hkError.Length > 0) return _hkError;
                if (!_running) return "";
                if (!_sampler.EtwRunning && _sampler.EtwError.Length > 0) return "No FPS and no game detection: " + _sampler.EtwError;
                return _cfg.On[OvlConfig.CpuTemp] ? _sampler.SensorProblem : "";
            }
        }

        /// <summary>Releases the hotkey while the user records a new one (ApplySettings registers it again).</summary>
        public void SuspendHotkey()
        {
            if (_hk != null) { _hk.Dispose(); _hk = null; }
            if (_watch != null) { _watch.Dispose(); _watch = null; }
            _hkError = "";
        }

        /// <summary>The hotkey: show / hide without changing the saved setting.</summary>
        private void Toggle()
        {
            if (_disposed || _cfg == null || !_cfg.Enabled) return;
            _visible = !_visible;
            ApplySettings();
        }

        /// <summary>Starts, stops or refreshes the overlay according to the settings: after load and after every change.</summary>
        public void ApplySettings()
        {
            if (_disposed || _preview) return;
            _error = "";
            try
            {
                _cfg = OvlConfig.Read(Store);
                MHelper = OvlMHelper.Look();
                if (!_cfg.Enabled) StopLooking();
                else if (_look == null)   // M-Helper starts, ends or gets other settings
                {
                    _look = new System.Windows.Forms.Timer { Interval = 2000 };
                    _look.Tick += delegate
                    {
                        if (MHelper.Same(OvlMHelper.Look())) return;
                        ApplySettings();
                        if (MHelperChanged != null) MHelperChanged();
                    };
                    _look.Start();
                }
                if (!_cfg.Enabled) { StopRun(); SuspendHotkey(); StopWaiting(); _visible = true; Release(); return; }
                if (!Own())
                {
                    StopRun(); SuspendHotkey();
                    _error = "The overlay runs in another open window of the lab.";
                    if (_wait == null)   // that window may close: take over then, with the settings it saved
                    {
                        _wait = new System.Windows.Forms.Timer { Interval = 5000 };
                        _wait.Tick += delegate { Store.Load(); ApplySettings(); };
                        _wait.Start();
                    }
                    return;
                }
                StopWaiting();
                if (MHelper.OverlayOn) { StopRun(); SuspendHotkey(); _visible = true; return; }   // back when M-Helper's is gone
                if (MHelper.HasHotkey)
                {
                    if (_watch == null) { SuspendHotkey(); _watch = new OvlKeyWatch(Toggle); }
                    _watch.Set(MHelper.Mods, MHelper.Vk);
                }
                else if (!_cfg.Hotkey) SuspendHotkey();
                else
                {
                    if (_watch != null) SuspendHotkey();
                    if (_hk == null) _hk = new OvlHotkeyWindow(Toggle);
                    _hkError = _hk.Register(_cfg.HotkeyMods, _cfg.HotkeyVk) ? "" : "Shortcut " + OvlConfig.HotkeyText(_cfg.HotkeyMods, _cfg.HotkeyVk) + " is in use by another program.";
                }
                if (!MHelper.HasHotkey && (!_cfg.Hotkey || _hkError.Length > 0)) _visible = true;   // no working hotkey to bring it back: never stay hidden
                if (!_visible) { StopRun(); return; }
                StartRun();
                _timer.Interval = _cfg.IntervalMs;
                _win.ResetLayout();
                DoTick();
            }
            catch (Exception ex) { _error = "Overlay: " + ex.Message; }
        }

        // One overlay per PC: the frame trace has one name for all, and a second lab window would take it from the first.
        private bool Own()
        {
            if (_one != null) return true;
            Mutex m = null;
            try
            {
                m = new Mutex(false, @"Global\GpuCurveLab.Overlay");
                bool got;
                try { got = m.WaitOne(0); } catch (AbandonedMutexException) { got = true; }
                if (got) { _one = m; return true; }
            }
            catch { }   // made by another Windows account: held there
            if (m != null) m.Dispose();
            return false;
        }

        private void Release()
        {
            if (_one == null) return;
            try { _one.ReleaseMutex(); } catch { }
            _one.Dispose(); _one = null;
        }

        private void StopLooking() { if (_look != null) { _look.Dispose(); _look = null; } }
        private void StopWaiting() { if (_wait != null) { _wait.Stop(); _wait.Dispose(); _wait = null; } }

        private void StartRun()
        {
            if (_running) return;
            if (_sampler == null) _sampler = new OvlSampler();
            _sampler.Start();
            _win = new OvlWindow();
            _timer = new System.Windows.Forms.Timer { Interval = _cfg.IntervalMs };
            _timer.Tick += delegate { DoTick(); };
            _timer.Start();
            _tick = 0;
            _runId++;   // a reading of an earlier run is thrown away
            _running = true;
        }

        private void StopRun()
        {
            _running = false;
            LastText = "";
            if (_timer != null) { _timer.Stop(); _timer.Dispose(); _timer = null; }
            if (_win != null) { _win.Close(); _win.Dispose(); _win = null; }
            if (_sampler != null) _sampler.Stop();
        }

        // Reads in the background and draws on the UI thread: a slow counter must not make the lab's window stutter.
        private void DoTick()
        {
            if (!_running) return;
            if (_reading) { _tickAgain = true; return; }
            SynchronizationContext ui = SynchronizationContext.Current;
            if (ui == null) return;
            OvlSampler sampler = _sampler;
            sampler.WantCpuMhz = _cfg.On[OvlConfig.CpuClock];
            sampler.WantCpuTemp = _cfg.On[OvlConfig.CpuTemp]; sampler.WantCpuPower = _cfg.On[OvlConfig.CpuPower];
            sampler.WantApi = _cfg.ShowApi && (_cfg.On[OvlConfig.Fps] || _cfg.On[OvlConfig.FpsAvg]);
            bool vram = _cfg.On[OvlConfig.Vram];
            int run = _runId;
            _tickAgain = false;
            _reading = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                OvlSnapshot s = null;
                try
                {
                    s = sampler.Sample();
                    if (vram && s.InFront) { double gb = _vramGb(); if (gb > 0) s.VramGB = gb; }
                }
                catch { }
                try
                {
                    ui.Post(delegate
                    {
                        _reading = false;
                        if (_disposed || !_running) return;
                        if (s != null && run == _runId) try { Draw(s); } catch { }
                        if (_tickAgain) DoTick();
                    }, null);
                }
                catch { _reading = false; }
            });
        }

        private void Draw(OvlSnapshot s)
        {
            AddGpu(s, _gpu());
            // Like RivaTuner: drawn inside the game window, only while the game is in front.
            Rectangle area = s.GamePid != 0 ? GameArea(s.GamePid) : Rectangle.Empty;
            List<List<OvlSeg>> rows = area.IsEmpty ? new List<List<OvlSeg>>() : Compose(_cfg, s);
            var said = new StringBuilder();
            foreach (List<OvlSeg> row in rows) { foreach (OvlSeg sg in row) said.Append(sg.Text).Append(' '); said.Append("/ "); }
            LastText = said.ToString();
            _win.Render(rows, _cfg, area);
            if (++_tick % (1000 / _timer.Interval) == 0) _win.KeepTop();
        }

        /// <summary>The lab's GPU reading; 0 there means no reading.</summary>
        internal static void AddGpu(OvlSnapshot s, Sample g)
        {
            if (g == null) return;
            if (g.TempC > 0) s.GpuTempC = g.TempC;
            if (g.PowerW > 0) s.GpuPowerW = g.PowerW;
            if (g.CoreMhz > 0) s.GpuMhz = g.CoreMhz;
            if (g.LoadPct >= 0) s.GpuUsage = g.LoadPct;
            if (g.VoltageMv > 0) s.GpuVoltMv = g.VoltageMv;
        }

        private Rectangle GameArea(int pid)
        {
            IntPtr fw = GetForegroundWindow();
            if (fw == IntPtr.Zero || IsIconic(fw)) return Rectangle.Empty;
            uint fp;
            GetWindowThreadProcessId(fw, out fp);
            RECT rc;
            if (fp != (uint)pid || !GetClientRect(fw, out rc)) return Rectangle.Empty;
            if (rc.R - rc.L < 400 || rc.B - rc.T < 300) return Rectangle.Empty;   // popups / flyouts, not a game window
            Point o = Point.Empty;
            if (!ClientToScreen(fw, ref o)) return Rectangle.Empty;
            return new Rectangle(o.X, o.Y, rc.R - rc.L, rc.B - rc.T);
        }

        private static string N(int? v) { return v.HasValue ? v.Value.ToString(CultureInfo.InvariantCulture) : null; }
        private static string N(double? v) { return v.HasValue ? ((int)Math.Round(v.Value)).ToString(CultureInfo.InvariantCulture) : null; }
        private static string Tenth(double? v) { return v.HasValue ? v.Value.ToString("0.0", CultureInfo.InvariantCulture) : null; }

        /// <summary>The rows as drawn. Missing values are left out, a row without any disappears.</summary>
        internal static List<List<OvlSeg>> Compose(OvlConfig c, OvlSnapshot s)
        {
            var rows = new List<List<OvlSeg>>();
            for (int row = 0; row < OvlConfig.RowCount; row++)
            {
                var r = new List<OvlSeg>();
                foreach (int i in c.Order[row])
                {
                    if (!c.On[i]) continue;
                    string v = null, unit = "";
                    switch (i)
                    {
                        case OvlConfig.CpuTemp: v = N(s.CpuTempC); unit = "°C"; break;
                        case OvlConfig.CpuPower: v = N(s.CpuPowerW); unit = "W"; break;
                        case OvlConfig.CpuUsage: v = N(s.CpuPercent); unit = "%"; break;
                        case OvlConfig.CpuClock: v = N(s.CpuMhz); unit = "MHz"; break;
                        case OvlConfig.GpuTemp: v = N(s.GpuTempC); unit = "°C"; break;
                        case OvlConfig.GpuPower: v = N(s.GpuPowerW); unit = "W"; break;
                        case OvlConfig.GpuUsage: v = N(s.GpuUsage); unit = "%"; break;
                        case OvlConfig.GpuClock: v = N(s.GpuMhz); unit = "MHz"; break;
                        case OvlConfig.GpuVolt: v = N(s.GpuVoltMv); unit = "mV"; break;
                        case OvlConfig.Vram: v = Tenth(s.VramGB); unit = "GB"; break;
                        case OvlConfig.RamUsed: v = Tenth(s.RamUsedGB); unit = "GB"; break;
                        case OvlConfig.RamLoad: v = N(s.RamPercent); unit = "%"; break;
                        case OvlConfig.Fps: v = N(s.Fps); unit = "FPS"; break;
                        case OvlConfig.FpsAvg: v = N(s.FpsAvg); unit = "avg"; break;
                    }
                    if (v == null) continue;
                    r.Add(new OvlSeg(v, c.ColorOf(i), 1));
                    r.Add(new OvlSeg(unit, c.ColorOf(i), 2));
                }
                if (r.Count == 0) continue;
                // The FPS label is the graphics API (DX12, Vulkan, OpenGL...) like RivaTuner, or "FPS".
                string label = row == OvlConfig.RowFps && c.ShowApi && !string.IsNullOrEmpty(s.Api) ? s.Api : OvlConfig.RowNames[row];
                r.Insert(0, new OvlSeg(label, c.RowColor[row], 0));
                rows.Add(r);
            }
            return rows;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { StopRun(); } catch { }   // waits for a reading under way
            StopLooking(); SuspendHotkey(); StopWaiting(); Release();
        }
    }
}
