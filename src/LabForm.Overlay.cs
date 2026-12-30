using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>The game overlay in the lab: Settings → Overlay options… (the overlay itself: Overlay.cs).</summary>
    internal sealed partial class LabForm
    {
        private OverlayService _overlay;

        private void InitOverlay()
        {
            _overlay = new OverlayService(new OvlStore(), delegate { return _last; }, delegate { return _nvml.UsedVramGb(); },
                Array.IndexOf(Environment.GetCommandLineArgs(), "--shot") > 0);
            _overlay.ApplySettings();
        }

        private void ShowOverlayOptions(Form owner)
        {
            using (var f = new OverlayOptions(this)) f.ShowDialog(owner);
        }

        /// <summary>Every change is saved and shown by the running overlay at once.</summary>
        private sealed class OverlayOptions : Form
        {
            private const int PerLine = 3;   // items side by side; a longer row goes on in the next line
            private static readonly string[] Fonts = { "Default", "Orbitron", "Tomorrow" };

            private readonly LabForm _lab;
            private readonly OverlayService _svc;
            private readonly OvlStore _st;
            private readonly OvlPainter _painter = new OvlPainter();
            private readonly ToolTip _tip = new ToolTip { AutoPopDelay = 15000 };
            private readonly DragCheckBox[] _item = new DragCheckBox[OvlConfig.ItemCount];
            private readonly Control[] _grip = new Control[OvlConfig.ItemCount];
            private readonly Button[] _itemCol = new Button[OvlConfig.ItemCount], _rowCol = new Button[OvlConfig.RowCount], _font = new Button[Fonts.Length];
            private CheckBox _on, _hotkey, _perItem, _api;
            private Button _key, _left, _right, _half, _one, _resetOrder;
            private NumericUpDown _size, _back;
            private PictureBox _preview;
            private readonly Panel _body = new Panel { BackColor = Card };   // holds everything: item places stay right when the window scrolls (small screens)
            private Label _status;
            private int _left0, _inner, _itemsTop, _cellW;
            private bool _loading, _recording, _dirty;

            private int S(int v) { return _lab.S(v); }

            public OverlayOptions(LabForm lab)
            {
                _lab = lab; _svc = lab._overlay; _st = _svc.Store; _painter.Scale = UiScale.ScaleAt(lab.Bounds);   // same size as in a game on this screen
                Text = "Game overlay"; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
                StartPosition = FormStartPosition.CenterParent; BackColor = Card; ForeColor = Txt; Font = SFont; AutoScaleMode = AutoScaleMode.None;
                HandleCreated += delegate { try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { } };   // dark title bar
                Load += delegate { UiScale.KeepOnScreen(this); };
                _loading = true;
                Build();
                Controls.Add(_body);
                ShowHotkey();
                _loading = false;
                _svc.MHelperChanged = delegate { if (_recording) StopRecording(); ShowHotkey(); Say("", false); };
                Say("", false);
            }

            private void Build()
            {
                OvlConfig c = OvlConfig.Read(_st);
                _left0 = S(18); _inner = S(610);
                int x1 = _left0 + S(96), y = S(12);

                _on = Check("Show GPU, CPU and FPS numbers in games", _left0, y, c.Enabled);
                _on.CheckedChanged += delegate { Change("enabled", _on.Checked, _on.Checked ? "Overlay on." : "Overlay off."); };
                y += S(26);
                var note = new Label { Text = "Drawn over the game in front while the lab is open, also from the tray. Use borderless or windowed mode: exclusive fullscreen can hide it.",
                    ForeColor = Dim, Font = SFont, Location = new Point(_left0, y), BackColor = Color.Transparent };
                _body.Controls.Add(note);
                y += Fit(note, _inner, 1) + S(6);

                _hotkey = Check("Show / hide with a shortcut", _left0, y + S(4), c.Hotkey);
                _hotkey.CheckedChanged += delegate { Change("hotkey", _hotkey.Checked, _hotkey.Checked ? "Shortcut on." : "Shortcut off."); };
                _key = Seg(OvlConfig.HotkeyText(c.HotkeyMods, c.HotkeyVk), _left0 + S(230), y, S(230));
                _key.Click += delegate { StartRecording(); };
                y += S(36);

                Caption("Position", _left0, y);
                _left = Seg("Top left", x1, y, S(92)); _right = Seg("Top right", x1 + S(98), y, S(92));
                _left.Click += delegate { Pick("position", "left", "Top left."); }; _right.Click += delegate { Pick("position", "right", "Top right."); };
                Caption("Update every", _left0 + S(326), y);
                _half = Seg("0.5 s", _left0 + S(426), y, S(70)); _one = Seg("1 s", _left0 + S(502), y, S(70));
                _half.Click += delegate { Pick("interval", "500", "Updating every 0.5 s."); }; _one.Click += delegate { Pick("interval", "1000", "Updating every second."); };
                y += S(38);

                Heading("LOOK", y); y += S(22);
                Caption("Font", _left0, y);
                for (int i = 0; i < Fonts.Length; i++)
                {
                    string f = Fonts[i];
                    _font[i] = Seg(f, x1 + i * S(98), y, S(92));
                    _font[i].Click += delegate { Pick("font", f, "Font: " + f + "."); };
                }
                y += S(34);
                Caption("Text size", _left0, y);
                _size = Number(x1, y, 9, 24, 1, c.FontPt, "Text size (points)"); Caption("pt", x1 + S(68), y);
                _size.ValueChanged += delegate { Change("fontsize", (int)_size.Value, ""); };
                Caption("Background", _left0 + S(326), y);
                _back = Number(_left0 + S(426), y, 0, 80, 5, c.Opacity, "Background (percent)"); Caption("%", _left0 + S(494), y);
                _back.ValueChanged += delegate { Change("opacity", (int)_back.Value, ""); };
                y += S(36);
                _preview = new PictureBox { Location = new Point(_left0, y), Size = new Size(_inner, S(100)), AccessibleName = "Preview" };
                _preview.Paint += PaintPreview;
                _body.Controls.Add(_preview);
                y += _preview.Height + S(12);

                Heading("ROWS, ITEMS AND COLOURS", y); y += S(22);
                _itemsTop = y; _cellW = (_inner - S(76)) / PerLine;
                for (int r = 0; r < OvlConfig.RowCount; r++)
                {
                    int row = r;
                    Caption(OvlConfig.RowNames[r], _left0, RowTop(r));
                    _rowCol[r] = Swatch("Colour of the " + OvlConfig.RowNames[r] + " row");
                    _rowCol[r].Location = new Point(_left0 + _inner - S(26), RowTop(r) + S(3));
                    _rowCol[r].Click += delegate { PickColour(OvlConfig.RowColorKey(row), OvlConfig.Read(_st).RowColor[row]); };
                }
                for (int i = 0; i < OvlConfig.ItemCount; i++)
                {
                    int item = i;
                    _grip[i] = Grip();
                    _item[i] = new DragCheckBox { Text = OvlConfig.ItemTitles[i], Font = SFont, ForeColor = Txt, BackColor = Card, AutoSize = true, Checked = c.On[i] };
                    _item[i].CheckedChanged += delegate { Change(OvlConfig.OnKey(item), _item[item].Checked, ""); };
                    _body.Controls.Add(_item[i]);
                    _itemCol[i] = Swatch("Colour of " + OvlConfig.ItemTitles[i]);
                    _itemCol[i].Click += delegate { PickColour(OvlConfig.ItemColorKey(item), OvlConfig.Read(_st).ColorOf(item)); };
                    HookDrag(_item[i], item); HookDrag(_grip[i], item);
                }
                Point api = Cell(OvlConfig.RowFps, OvlConfig.RowLength(OvlConfig.RowFps));   // not an item: always after them
                _api = Check("Graphics API", api.X + S(12), api.Y + S(4), c.ShowApi);
                _api.CheckedChanged += delegate { Change("showapi", _api.Checked, ""); };
                _tip.SetToolTip(_api, "Names the row after what the game draws with (DX12, Vulkan…), when that can be told.");
                _tip.SetToolTip(_item[OvlConfig.CpuTemp], "Read through the free PawnIO driver (pawnio.eu).\nOn MSI laptops the laptop's own reading, when it is there.");
                _tip.SetToolTip(_item[OvlConfig.CpuClock], "The fastest core right now.");
                _tip.SetToolTip(_item[OvlConfig.FpsAvg], "Since the game started, counting only while it is in front.\nTo start again, turn the overlay off and on.");
                y = RowTop(OvlConfig.RowCount) + S(4);
                _perItem = Check("A different colour for each item", _left0, y + S(4), c.PerItem);
                _perItem.CheckedChanged += delegate { Change("peritem", _perItem.Checked, ""); };
                int rw = TextRenderer.MeasureText("Reset order", SFont).Width + S(20);
                _resetOrder = Seg("Reset order", _left0 + _inner - rw, y, rw);
                _resetOrder.Click += delegate { for (int r = 0; r < OvlConfig.RowCount; r++) _st.Set(OvlConfig.OrderKey(r), null); Apply("Order reset."); };
                y += S(32);
                Caption("Drag an item to move it within its row.", _left0, y);
                y += S(32);
                if (PawnIoSetup.Missing)
                {
                    int pw = TextRenderer.MeasureText("Install PawnIO", SFont).Width + S(28);
                    _pawnNote = new Label { Text = "The CPU temperature needs PawnIO, a free driver that reads the PC's sensors. It is not installed on this PC.", ForeColor = Dim, Font = SFont, Location = new Point(_left0, y), BackColor = Color.Transparent };
                    _body.Controls.Add(_pawnNote); int ph = Fit(_pawnNote, _inner - pw - S(16), 2);
                    _pawn = Seg("Install PawnIO", _left0 + _inner - pw, y, pw); _pawn.Top = y + Math.Max(0, (ph - _pawn.Height) / 2);
                    _pawn.Click += delegate { InstallPawnIo(); }; _tip.SetToolTip(_pawn, PawnIoSetup.What);
                    y += Math.Max(ph, _pawn.Height) + S(14);
                }

                Button close = _lab.SBtn("Close", Accent); _lab.SizeButton(close);
                close.Location = new Point(_left0, y); close.DialogResult = DialogResult.OK;
                _body.Controls.Add(close); AcceptButton = close; CancelButton = close;
                _status = new Label { Font = SFont, AutoEllipsis = true, BackColor = Color.Transparent, Location = new Point(close.Right + S(14), y), Size = new Size(_left0 + _inner - close.Right - S(14), close.Height), TextAlign = ContentAlignment.MiddleLeft };
                _body.Controls.Add(_status);
                ClientSize = _body.Size = new Size(_inner + 2 * _left0, close.Bottom + S(14));
                ShowState(c);
            }

            // ---------------- pieces ----------------

            private void Heading(string t, int y) { _body.Controls.Add(new Label { Text = t, ForeColor = Dim, Font = SStep, AutoSize = true, Location = new Point(_left0, y), BackColor = Color.Transparent }); }
            private void Caption(string t, int x, int y) { _body.Controls.Add(new Label { Text = t, ForeColor = Dim, Font = SFont, AutoSize = true, Location = new Point(x, y + S(5)), BackColor = Color.Transparent }); }

            private CheckBox Check(string t, int x, int y, bool on)
            {
                var b = new CheckBox { Text = t, Font = SFont, ForeColor = Txt, BackColor = Color.Transparent, AutoSize = true, Location = new Point(x, y), Checked = on };
                _body.Controls.Add(b); return b;
            }

            private Button Seg(string t, int x, int y, int w)
            {
                Button b = _lab.ViewButton(t, new Point(x, y), new Size(w, S(28)));
                b.Font = SFont; b.FlatAppearance.MouseOverBackColor = Hover;
                _body.Controls.Add(b); return b;
            }

            private NumericUpDown Number(int x, int y, int min, int max, int step, int v, string name)
            {
                var n = new NumericUpDown { Location = new Point(x, y + S(2)), Width = S(62), Minimum = min, Maximum = max, Increment = step, Value = v, BackColor = Bg, ForeColor = Txt, BorderStyle = BorderStyle.FixedSingle, AccessibleName = name };
                _body.Controls.Add(n); return n;
            }

            private Button Swatch(string name)
            {
                var b = new FlatButton { Size = new Size(S(26), S(22)), FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false, Cursor = Cursors.Hand, AccessibleName = name };
                b.FlatAppearance.BorderColor = Line;
                b.BackColorChanged += delegate { b.FlatAppearance.MouseOverBackColor = b.FlatAppearance.MouseDownBackColor = b.BackColor; };
                _body.Controls.Add(b); return b;
            }

            private Control Grip()
            {
                var p = new Panel { Size = new Size(S(12), S(22)), BackColor = Card, Cursor = Cursors.SizeAll };
                p.Paint += (s, e) =>
                {
                    int d = Math.Max(2, S(2));
                    using (var b = new SolidBrush(Dim)) for (int k = 0; k < 6; k++) e.Graphics.FillRectangle(b, S(1) + k % 2 * S(4), S(5) + k / 2 * S(4), d, d);
                };
                _body.Controls.Add(p); return p;
            }

            private static void Mark(Button b, bool on)
            {
                b.BackColor = on ? Accent : Line;
                b.FlatAppearance.MouseOverBackColor = b.FlatAppearance.MouseDownBackColor = on ? AccentHover : Hover;
            }

            /// <summary>Everything that follows from the settings: marked buttons, item places, colours, the preview.</summary>
            private void ShowState(OvlConfig c)
            {
                Mark(_left, !c.Right); Mark(_right, c.Right); Mark(_half, c.IntervalMs == 500); Mark(_one, c.IntervalMs != 500);
                for (int i = 0; i < Fonts.Length; i++) Mark(_font[i], c.FontKey == Fonts[i]);
                bool moved = false;
                for (int r = 0; r < OvlConfig.RowCount; r++)
                {
                    moved |= !OvlConfig.IsDefaultOrder(c.Order[r], r);
                    _rowCol[r].BackColor = c.RowColor[r]; _rowCol[r].Visible = !c.PerItem;
                    for (int n = 0; n < c.Order[r].Length; n++)
                    {
                        int i = c.Order[r][n]; Point p = Cell(r, n);
                        _grip[i].Location = new Point(p.X, p.Y + S(3));
                        _item[i].Location = new Point(p.X + S(12), p.Y + S(4));
                        _itemCol[i].Location = new Point(p.X + _cellW - S(34), p.Y + S(3));
                        _itemCol[i].BackColor = c.ColorOf(i); _itemCol[i].Visible = c.PerItem;
                    }
                }
                _resetOrder.Visible = moved;
                _preview.Invalidate();
            }

            /// <summary>The shortcut in use: M-Helper's when it has one, and then it is changed there.</summary>
            private Button _pawn; private Label _pawnNote;
            /// <summary>Says what it is for, then downloads and installs it by itself.</summary>
            private void InstallPawnIo()
            {
                if (MessageBox.Show(this, "Install PawnIO?\n\n" + PawnIoSetup.What + "\n\nThe lab downloads the official installer from GitHub (about 3 MB), checks its signature and installs it by itself. To remove it later: Windows Settings, Apps, PawnIO.", "Install PawnIO", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
                _pawn.Enabled = false; Action<Action> ui = a => { try { BeginInvoke(a); } catch (InvalidOperationException) { } };   // the window may be closed meanwhile: the installation goes on
                new System.Threading.Thread(() => { string r = PawnIoSetup.Install(t => ui(() => _pawnNote.Text = t)); ui(() => PawnIoDone(r)); }) { IsBackground = false, Name = "PawnIO" }.Start();
            }
            private void PawnIoDone(string result)
            {
                bool failed = result != null && result != "restart"; _pawn.Visible = failed; _pawn.Enabled = failed;
                _pawnNote.ForeColor = failed ? Warn : Good;
                _pawnNote.Text = result == null ? "PawnIO is installed. The CPU temperature shows up in the overlay within 10 seconds." : failed ? "PawnIO was not installed: " + result + "." : "PawnIO is installed. Restart the PC to see the CPU temperature.";
                if (result == null) _status.Text = "";   // it still says that PawnIO is missing
                if (failed && MessageBox.Show(this, "PawnIO was not installed: " + result + ".\n\nOpen its official download page?", "Install PawnIO", MessageBoxButtons.YesNo) == DialogResult.Yes)
                    try { System.Diagnostics.Process.Start(ExplorerExe, "\"" + PawnIoSetup.Page + "\""); } catch { }
            }

            private void ShowHotkey()
            {
                OvlConfig c = OvlConfig.Read(_st); OvlMHelper m = _svc.MHelper;
                bool was = _loading; _loading = true;
                _hotkey.Checked = m.HasHotkey || c.Hotkey; _hotkey.AutoCheck = !m.HasHotkey;
                _loading = was;
                _key.Text = m.HasHotkey ? OvlConfig.HotkeyText(m.Mods, m.Vk) + "  (M-Helper)" : OvlConfig.HotkeyText(c.HotkeyMods, c.HotkeyVk);
                _key.ForeColor = m.HasHotkey ? Dim : Txt;
                string tip = m.HasHotkey ? "M-Helper's overlay shortcut is used here too. Change it in M-Helper." : "Click, then press the keys you want.";
                _tip.SetToolTip(_key, tip); _tip.SetToolTip(_hotkey, tip);
            }

            // ---------------- changes ----------------

            private void Change(string key, bool on, string said) { Change(key, on ? 1 : 0, said); }
            private void Change(string key, int v, string said) { if (_loading) return; _st.Set(key, v); Apply(said); }
            private void Pick(string key, string v, string said) { _st.Set(key, v); Apply(said); }

            private void Apply(string said)
            {
                if (_recording) StopRecording();
                ShowState(OvlConfig.Read(_st));
                _svc.ApplySettings();
                if (_dragging) { _dirty = true; return; }   // written when the item is dropped
                Save(said);
            }

            private void Save(string said)
            {
                string err = _st.Save();
                _dirty = err != null;
                Say(err == null ? said : "Could not save: " + err, err != null);
            }

            private void Say(string t, bool warn)
            {
                string problem = _recording || warn ? "" : _svc.Status;
                _status.Text = problem.Length > 0 ? problem : t;
                _status.ForeColor = warn || problem.Length > 0 ? Warn : Dim;
            }

            private void PickColour(string key, Color now)
            {
                using (var d = new ColorDialog { AnyColor = true, FullOpen = true, Color = now })
                    if (d.ShowDialog(this) == DialogResult.OK) Pick(key, OvlConfig.ToHex(d.Color), "Colour set.");
            }

            protected override void OnFormClosed(FormClosedEventArgs e)
            {
                _svc.MHelperChanged = null;
                EndDrag(true);
                if (_recording) { StopRecording(); _svc.ApplySettings(); }
                if (_dirty) _st.Save();
                base.OnFormClosed(e);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { _painter.Dispose(); _tip.Dispose(); }
                base.Dispose(disposing);
            }

            // ---------------- hotkey: click the button, press the keys (Esc cancels) ----------------

            private void StartRecording()
            {
                if (_recording) return;
                if (_svc.MHelper.HasHotkey) { Say("The shortcut comes from M-Helper: change it there.", true); return; }
                _recording = true;
                _svc.SuspendHotkey();   // so that pressing the present combination reaches this window
                _key.Text = "Press keys…  (Esc = cancel)"; _key.ForeColor = Warn;
                Say("Press the keys you want, e.g. Ctrl+Alt+G or F10.", false);
            }

            private void StopRecording()
            {
                _recording = false;
                ShowHotkey();
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (_dragging && keyData == Keys.Escape) { EndDrag(false); return true; }
                if (!_recording) return base.ProcessCmdKey(ref msg, keyData);
                Keys key = keyData & Keys.KeyCode, mods = keyData & Keys.Modifiers;
                if (key == Keys.ShiftKey || key == Keys.ControlKey || key == Keys.Menu || key == Keys.LWin || key == Keys.RWin || key == Keys.None) return true;   // wait for the real key
                if (key == Keys.Escape && mods == Keys.None) { StopRecording(); _svc.ApplySettings(); Say("", false); return true; }
                // Shift + letter would swallow that capital letter in every program: only F-keys go without Ctrl or Alt.
                if (!(key >= Keys.F1 && key <= Keys.F24) && (mods & (Keys.Control | Keys.Alt)) == Keys.None)
                {
                    Say("Add Ctrl or Alt (only F-keys work alone or with Shift).", true);
                    return true;
                }
                int m = ((mods & Keys.Alt) != 0 ? 1 : 0) | ((mods & Keys.Control) != 0 ? 2 : 0) | ((mods & Keys.Shift) != 0 ? 4 : 0);
                _st.Set("hotkeymods", m); _st.Set("hotkeyvk", (int)key); _st.Set("hotkey", true);
                _loading = true; _hotkey.Checked = true; _loading = false;
                Apply("Shortcut: " + OvlConfig.HotkeyText(m, (int)key) + ".");
                return true;
            }

            // ---------------- item places, drag to reorder (inside a row) ----------------

            // The FPS row also holds the "Graphics API" box, after its items.
            private static int RowLines(int row) { return (OvlConfig.RowLength(row) + (row == OvlConfig.RowFps ? 1 : 0) + PerLine - 1) / PerLine; }

            private int RowTop(int row)
            {
                int line = 0;
                for (int r = 0; r < row; r++) line += RowLines(r);
                return _itemsTop + line * S(30);
            }

            private Point Cell(int row, int n) { return new Point(_left0 + S(44) + n % PerLine * _cellW, RowTop(row) + n / PerLine * S(30)); }

            /// <summary>A tick box that can be dragged: the click that ends a drag must not tick it.</summary>
            private sealed class DragCheckBox : CheckBox
            {
                public bool Dragged;
                protected override void OnClick(EventArgs e) { if (!Dragged) base.OnClick(e); }
            }

            private int _dragItem = -1;   // item under the pressed mouse button
            private bool _dragging;       // moved far enough: a drag, not a click
            private Point _dragFrom;
            private string _orderBefore;  // the row's saved order when the drag began (null = default)

            private void HookDrag(Control c, int item)
            {
                c.MouseDown += (s, e) =>
                {
                    _item[item].Dragged = false;
                    if (e.Button != MouseButtons.Left) return;
                    _dragItem = item; _dragFrom = c.PointToScreen(e.Location);
                };
                c.MouseMove += (s, e) => { if (_dragItem == item) DragTo(c.PointToScreen(e.Location)); };
                c.MouseUp += (s, e) => EndDrag(true);
                c.MouseCaptureChanged += (s, e) => { if (!c.Capture) EndDrag(true); };
                c.KeyDown += (s, e) => _item[item].Dragged = false;   // the space bar still ticks it
            }

            private void DragTo(Point screen)
            {
                int item = _dragItem, row = OvlConfig.RowOf(item);
                if (!_dragging)
                {
                    Size min = SystemInformation.DragSize;
                    if (Math.Abs(screen.X - _dragFrom.X) <= min.Width && Math.Abs(screen.Y - _dragFrom.Y) <= min.Height) return;
                    _dragging = true;
                    _orderBefore = _st.Get(OvlConfig.OrderKey(row));
                    _item[item].Dragged = true; _item[item].ForeColor = Warn;
                }
                // The item takes the place under the mouse; the others close up. Outside the row = the nearest place in it.
                Point p = _body.PointToClient(screen);
                int col = Math.Max(0, Math.Min(PerLine - 1, (p.X - Cell(row, 0).X) / _cellW));
                int line = Math.Max(0, Math.Min(RowLines(row) - 1, (p.Y - Cell(row, 0).Y) / S(30)));
                var order = new List<int>(OvlConfig.Read(_st).Order[row]);
                int to = Math.Min(order.Count - 1, line * PerLine + col);
                if (order.IndexOf(item) == to) return;
                order.Remove(item); order.Insert(to, item);
                int[] now = order.ToArray();
                _st.Set(OvlConfig.OrderKey(row), OvlConfig.IsDefaultOrder(now, row) ? null : OvlConfig.OrderText(now));
                Apply("");
            }

            private void EndDrag(bool keep)
            {
                int item = _dragItem; bool was = _dragging;
                _dragItem = -1; _dragging = false;
                if (!was) return;
                _item[item].ForeColor = Txt;
                if (!keep) { _st.Set(OvlConfig.OrderKey(OvlConfig.RowOf(item)), _orderBefore); Apply("Order put back."); }
                else if (_dirty) Save("Order saved.");
            }

            // ---------------- preview ----------------

            /// <summary>Drawn by the overlay's own painter on a game-like backdrop, so the outline shows on light and dark.</summary>
            private void PaintPreview(object sender, PaintEventArgs e)
            {
                Graphics g = e.Graphics; Rectangle r = _preview.ClientRectangle;
                using (var sky = new LinearGradientBrush(r, Color.FromArgb(150, 190, 225), Color.FromArgb(60, 70, 60), 90f)) g.FillRectangle(sky, r);
                using (var sun = new SolidBrush(Color.FromArgb(235, 240, 245))) g.FillEllipse(sun, r.Width * 2 / 3, -r.Height / 3, r.Height, r.Height);
                OvlConfig c = OvlConfig.Read(_st);
                var demo = new OvlSnapshot { CpuTempC = 71, CpuPercent = 37, CpuPowerW = 54, CpuMhz = 4950, GpuTempC = 68, GpuPowerW = 112, GpuUsage = 96, GpuMhz = 2310, GpuVoltMv = 885, VramGB = 6.4, RamUsedGB = 11.8, RamPercent = 37, Fps = 144, FpsAvg = 138, Api = "DX12" };
                List<List<OvlSeg>> rows = OverlayService.Compose(c, demo);
                if (rows.Count == 0) return;
                using (Bitmap b = _painter.Draw(rows, c, 0))
                {
                    // Big text: shrink the picture to fit the box rather than cut rows off.
                    float k = Math.Min(1f, Math.Min((r.Height - S(12)) / (float)b.Height, (r.Width - S(16)) / (float)b.Width));
                    int w = (int)(b.Width * k), h = (int)(b.Height * k);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(b, c.Right ? r.Width - w - S(8) : S(8), S(6), w, h);
                }
            }
        }
    }
}
