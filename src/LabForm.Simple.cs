using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// Simple / Advanced views. Advanced = the full lab (chart, tables, every setting, memory overclock, point editor).
    /// Simple = three steps (learn, scan, choose) with big readable controls; the window sizes itself to it.
    /// Simple drives the same actions as Advanced (StartProfile, StartScan, UseResult, ResetCurve) and mirrors its texts.
    /// </summary>
    internal sealed partial class LabForm
    {
        private bool _advanced;
        private readonly List<Control> _advControls = new List<Control>();
        private Size _advClient, _advMin;
        private readonly List<Button[]> _viewButtons = new List<Button[]>();
        private static float _k { get { return UiScale.K; } }   // 1 = 96 dpi

        private Panel _simple, _sView, _sCard1, _sCard2, _sCard3, _sProg;
        private readonly Dictionary<string, Label> _sTile = new Dictionary<string, Label>();
        private readonly List<Panel> _sTiles = new List<Panel>();
        private Label _s1Note, _s1Status, _s2Note, _s2Status, _s2Count, _s3Note, _s3Foot;
        private Button _s1Go, _s1Stop, _s2Go, _s2Stop, _s3Reset;
        private CheckBox _s3Auto;
        private int _lastMemC;
        private double _sProgValue; private bool _sProgDone;
        private readonly SimpleOption[] _sOpt = new SimpleOption[3];
        private string _sSig = "";
        private static Font SFont = UiScale.F("Segoe UI", 10f), SBold = UiScale.F("Segoe UI Semibold", 10f),
            SStep = UiScale.F("Segoe UI", 8.5f, FontStyle.Bold), STitle = UiScale.F("Segoe UI Semibold", 13f),
            SValue = UiScale.F("Segoe UI Semibold", 15f), STile = UiScale.F("Segoe UI Semibold", 15f);
        private static readonly Color Inner = Color.FromArgb(17, 19, 25);

        private sealed class SimpleOption
        {
            public Panel Box; public Label Title, Value, Sub; public Button Go; public Smart.Pick Pick; public bool Active;
        }

        private string ViewFile { get { return Path.Combine(_dir, "view.txt"); } }   // "simple" (default) or "advanced"

        // ---------------- update card / notices in Simple ----------------

        private bool _updOn;          // the update card is meant to be on screen
        private Form _updPop;         // Simple view: the card's own small window (its place in Advanced, the chart, is hidden)
        private Point _updLoc;        // the card's place in the chart

        /// <summary>Shows or hides the update card where the current view can see it: in the chart (Advanced) or in a
        /// small window over the lab (Simple). The card's controls and logic are the same in both places.</summary>
        private void PlaceUpdCard()
        {
            if (_updCard == null) return;
            if (_updCard.Parent == _chart) _updLoc = _updCard.Location;
            if (_advanced || !_updOn)
            {
                if (_updCard.Parent != _chart) { _chart.Controls.Add(_updCard); _updCard.Location = _updLoc; _updClose.Visible = !_updWorking; }   // out of the window first
                _updCard.Visible = _updOn;
                if (_updOn) _updCard.BringToFront();
                if (_updPop != null) { Form p = _updPop; _updPop = null; p.Close(); p.Dispose(); }
                return;
            }
            if (_updPop == null || _updPop.IsDisposed)
            {
                if (!Visible || WindowState == FormWindowState.Minimized) return;   // in the tray / minimised: opens when the lab is back (Resize / VisibleChanged)
                int pad = S(12);
                var f = new Form
                {
                    Text = LabPaths.AppName + " update", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                    ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, BackColor = Bg, Font = Font, Icon = Icon, Owner = this,
                    AutoScaleMode = AutoScaleMode.None, ClientSize = new Size(_updCard.Width + 2 * pad, _updCard.Height + 2 * pad)
                };
                f.HandleCreated += delegate { try { int on = 1; DwmSetWindowAttribute(f.Handle, 20, ref on, 4); } catch { } };   // dark title bar
                f.FormClosing += delegate(object o, FormClosingEventArgs e)
                {
                    if (_updPop != f) return;   // closed from PlaceUpdCard
                    if (e.CloseReason == CloseReason.UserClosing && _updWorking) { e.Cancel = true; return; }   // downloading: wait for it
                    _updPop = null; _updOn = false;
                    _chart.Controls.Add(_updCard); _updCard.Location = _updLoc; _updCard.Visible = false;   // keep the card alive
                };
                f.Controls.Add(_updCard); _updCard.Location = new Point(pad, pad); _updCard.Visible = true;
                _updClose.Visible = false;   // the window's own close button does it
                Rectangle me = Bounds;
                f.Location = new Point(me.Left + (me.Width - f.Width) / 2, me.Top + Math.Min(S(140), (me.Height - f.Height) / 2));
                _updPop = f;
                f.Show(this);
            }
            else
            {
                if (!Visible || WindowState == FormWindowState.Minimized) return;
                _updCard.Visible = true; _updClose.Visible = false;
                if (!_updPop.Visible) _updPop.Show();   // hidden with the lab (tray): back with it (audit F-18)
                _updPop.Activate();
            }
        }

        /// <summary>Simple view only (Advanced shows these in the curve card): a message that must not go unseen.</summary>
        private void SimpleNotice(string text)
        {
            if (_advanced || string.IsNullOrEmpty(text) || !IsHandleCreated) return;
            BeginInvoke((MethodInvoker)delegate { if (!_closing && !IsDisposed) MessageBox.Show(this, text, LabPaths.AppName); });
        }

        // ---------------- view switch ----------------

        /// <summary>A "VIEW: [Simple] [Advanced]" card. Every copy stays in step (one in each view).</summary>
        private Panel ViewSwitch(Point at, Size size)
        {
            var p = new Panel { Location = at, Size = size, BackColor = Card };
            p.Controls.Add(new Label { Text = "VIEW", ForeColor = Dim, Font = UiScale.F("Segoe UI", 9.5f, FontStyle.Bold), Location = new Point(10, 7), AutoSize = true });
            int bw = (size.Width - 24) / 2;
            var s = ViewButton("Simple", new Point(10, 32), new Size(bw, 28));
            var a = ViewButton("Advanced", new Point(14 + bw, 32), new Size(bw, 28));
            s.Click += delegate { SetView(false); };
            a.Click += delegate { SetView(true); };
            p.Controls.Add(s); p.Controls.Add(a);
            _viewButtons.Add(new[] { s, a });
            var set = ViewButton("Settings", new Point(size.Width - 80, 5), new Size(70, 22));
            set.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            set.FlatAppearance.MouseOverBackColor = Hover;
            set.Click += delegate { ShowSettings(); };
            p.Controls.Add(set);
            Round(p, 12);
            return p;
        }

        /// <summary>The scan settings in a small window, for both views (Advanced also shows them in its scan card).
        /// Every change goes through the Advanced controls, so it is saved and the plan rebuilt exactly as there.</summary>
        private const string S3FootText = "Applied settings stay in the driver after you close the app; Reapply brings them back after a reboot or sleep.";

        private void ShowSettings()
        {
            bool busy = _scan != null && _scan.Running;
            int wrap = S(430);
            using (var f = new Form { Text = "Settings", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, BackColor = Card, ForeColor = Txt, Font = SFont,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 0, S(18), S(16)) })
            {
                f.HandleCreated += delegate { try { int on = 1; DwmSetWindowAttribute(f.Handle, 20, ref on, 4); } catch { } };   // dark title bar
                var col = new FlowLayoutPanel { Location = new Point(S(18), S(14)), FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Card };
                f.Controls.Add(col);
                Func<string, Color, Font, Label> text = (t, c, fnt) => new Label { Text = t, ForeColor = c, Font = fnt, AutoSize = true, MaximumSize = new Size(wrap, 0), BackColor = Color.Transparent };
                Func<string, Label> inline = t => { Label l = text(t, Txt, SFont); l.Margin = new Padding(0, S(5), S(4), 0); return l; };
                Func<NumericUpDown, NumericUpDown> twin = src => new NumericUpDown { Minimum = src.Minimum, Maximum = src.Maximum, Increment = src.Increment, Value = src.Value,
                    Width = S(80), BackColor = Bg, ForeColor = Txt, BorderStyle = BorderStyle.FixedSingle, Enabled = !busy, Margin = new Padding(0, S(2), S(6), 0) };
                Action<Control[]> row = cs =>
                {
                    var r = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, S(8), 0, 0), BackColor = Card };
                    r.Controls.AddRange(cs); col.Controls.Add(r);
                };
                Action<string> note = t => { Label l = text(t, Dim, SFont); l.Margin = new Padding(0, S(2), 0, S(4)); col.Controls.Add(l); };

                Label head = text("SCAN", Dim, SStep); head.Margin = new Padding(0); col.Controls.Add(head);
                NumericUpDown max = twin(_numMax), from = twin(_numFrom), to = twin(_numTo), step = twin(_numStep);
                from.Enabled = to.Enabled = !busy && _numFrom.Enabled;
                row(new Control[] { inline("Try up to: stock +"), max, inline("MHz") });
                note("The highest clock the scan tries at each voltage. Above +" + Search.DefaultMaxAboveStockMhz + " MHz it warns before it starts: a failed step that high can freeze the PC.");
                row(new Control[] { inline("Voltages"), from, inline("to"), to, inline("mV, every"), step, inline("mV") });
                note(RangeNote.Replace("\n", " ") + (_typicalMv > 0 ? "" : " Profile the GPU first to set it."));
                note(StepNote.Replace("\n", " "));
                note("Results you already have are kept: these only change which voltages are tested.");
                Button more = SBtn("Test options…", Line); SizeButton(more); more.Enabled = !busy; more.Margin = new Padding(0, S(6), 0, 0);
                more.Click += delegate { ShowScanOptions(f); };
                col.Controls.Add(more);
                if (busy) { Label w = text("The scan is running: stop it to change these.", Warn, SBold); w.Margin = new Padding(0, S(6), 0, 0); col.Controls.Add(w); }

                // CURVE: the twins of the curve card's margin and point-editor controls (LabForm.Points.cs)
                Label headC = text("CURVE", Dim, SStep); headC.Margin = new Padding(0, S(14), 0, 0); col.Controls.Add(headC);
                NumericUpDown margin = twin(_numMargin); margin.Enabled = true;
                row(new Control[] { inline("Safety margin"), margin, inline("MHz") });
                note("Applied clocks sit this far under what the scan proved, at every voltage. 15 is one clock step. If games crash on the applied curve, try 30 or 45. It changes the recommendations and the next Apply.");
                var points = new CheckBox { Text = "Point editor", Checked = _chkPoints.Checked, AutoSize = true, ForeColor = Txt, Font = SFont, BackColor = Color.Transparent,
                    Margin = new Padding(0, S(10), 0, 0) };
                col.Controls.Add(points);
                note("Adds \"Edit…\" to the curve card (Advanced view, once the scan has results): pull single points of the applied curve down by hand, never above what the scan proved.");

                Label headO = text("GAME OVERLAY", Dim, SStep); headO.Margin = new Padding(0, S(14), 0, 0); col.Controls.Add(headO);
                Button ovl = SBtn("Overlay options…", Line); SizeButton(ovl); ovl.Enabled = _overlay != null; ovl.Margin = new Padding(0, S(6), 0, 0);
                ovl.Click += delegate { ShowOverlayOptions(f); };
                col.Controls.Add(ovl);

                Label headW = text("WINDOWS", Dim, SStep); headW.Margin = new Padding(0, S(14), 0, 0); col.Controls.Add(headW);
                var start = new CheckBox { Text = "Start with Windows, in the tray", Checked = TrayTask.On, AutoSize = true, ForeColor = Txt, Font = SFont, BackColor = Color.Transparent, Margin = new Padding(0, S(6), 0, 0) };
                bool undo = false;
                start.CheckedChanged += delegate
                {
                    if (undo) return;
                    string err;
                    if (!start.Checked) { TrayTask.Remove(); return; }
                    if (TrayTask.Install(out err)) return;
                    MessageBox.Show(f, "Could not switch it on: " + err, start.Text); undo = true; start.Checked = false; undo = false;
                };
                col.Controls.Add(start);
                note("For the overlay and the tray readings. Your applied curve doesn't need it: that is \"Reapply at startup / wake\".");

                max.ValueChanged += delegate { _numMax.Value = max.Value; };
                // one end can push the other (never an empty range): show what the card's boxes ended up with
                from.ValueChanged += delegate { _numFrom.Value = from.Value; if (to.Value != _numTo.Value) to.Value = _numTo.Value; };
                to.ValueChanged += delegate { _numTo.Value = to.Value; if (from.Value != _numFrom.Value) from.Value = _numFrom.Value; };
                step.ValueChanged += delegate { _numStep.Value = step.Value; };
                margin.ValueChanged += delegate { _numMargin.Value = margin.Value; if (margin.Value != _numMargin.Value) margin.Value = _numMargin.Value; };
                points.CheckedChanged += delegate { _chkPoints.Checked = points.Checked; };

                Button close = SBtn("Close", Accent); SizeButton(close);
                close.Margin = new Padding(0, S(4), S(8), 0);
                close.DialogResult = DialogResult.OK;
                // in one row with Close: the window is as tall as a 300 % screen allows
                Button exp = SBtn("Export results…", Line), imp = SBtn("Import results…", Line); SizeButton(exp); SizeButton(imp); exp.Margin = close.Margin; imp.Margin = close.Margin;
                exp.Click += delegate { ExportResults(f); }; imp.Click += delegate { ImportResults(f); };
                row(new Control[] { close, exp, imp });
                f.AcceptButton = close; f.CancelButton = close;
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--opensettings") > 0)   // debug: picture of the window, then close it
                    f.Shown += delegate
                    {
                        var t = new Timer { Interval = 500 };
                        t.Tick += delegate
                        {
                            t.Stop();
                            using (var bm = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bm, new Rectangle(Point.Empty, f.Size)); bm.Save(Path.Combine(_dir, "settings-shot.png")); }
                            f.Close();
                        };
                        t.Start();
                    };
                f.Load += delegate { UiScale.KeepOnScreen(f); };
                f.ShowDialog(this);
            }
        }

        private Button ViewButton(string text, Point at, Size size)
        {
            var b = new FlatButton { Text = text, Location = at, Size = size, FlatStyle = FlatStyle.Flat, BackColor = Line, ForeColor = Txt, UseVisualStyleBackColor = false, Cursor = Cursors.Hand, Font = UiScale.F("Segoe UI", 9f) };
            b.FlatAppearance.BorderSize = 0;
            Round(b, 7);
            return b;
        }

        private void SetView(bool advanced)
        {
            if (advanced == _advanced) return;
            _advanced = advanced;
            try { LabPaths.WriteAtomic(ViewFile, advanced ? "advanced" : "simple"); } catch { }
            ApplyView();
        }

        /// <summary>Shows one view and sizes the window to it (Simple: to its content; Advanced: the lab's own size).</summary>
        private void ApplyView()
        {
            if (_advClient.Width == 0) return;   // not laid out yet (Load calls this again)
            SuspendLayout();
            foreach (Button[] pair in _viewButtons)
            {
                pair[0].BackColor = _advanced ? Line : Accent; pair[1].BackColor = _advanced ? Accent : Line;
                pair[0].FlatAppearance.MouseOverBackColor = _advanced ? Hover : AccentHover;
                pair[1].FlatAppearance.MouseOverBackColor = _advanced ? AccentHover : Hover;
            }
            Point keep = Location;
            if (_advanced)
            {
                _simple.Visible = false;
                foreach (Control c in _advControls) c.Visible = true;
                MaximumSize = Size.Empty; MinimumSize = Size.Empty;
                WindowState = FormWindowState.Normal; MaximizeBox = true;
                // never bigger than the screen: FitToWindow lays the cards out for what is left
                Rectangle area = UiScale.Area(this); Size frame = Size - ClientSize;
                ClientSize = new Size(Math.Min(_advClient.Width, Math.Max(_fitW0, area.Width - frame.Width)), Math.Min(_advClient.Height, area.Height - frame.Height)); MinimumSize = _advMin;
                RefreshScanList();   // it places the tick box by reading Visible, which reads false while the cards are hidden
                Relayout();
                FitToWindow();   // the cards follow the window again (the size may not have changed: no Resize then)
            }
            else
            {
                foreach (Control c in _advControls) c.Visible = false;
                _simple.Visible = true;
                if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
                MaximizeBox = false;
                SimpleTick(_last);
                SimpleLayout();
            }
            ResumeLayout(true);
            PlaceUpdCard();   // the update card follows the view (chart, or its own window)
            // keep the window on its screen after the size change
            Rectangle wa = UiScale.Area(this);
            Location = new Point(Math.Max(wa.Left, Math.Min(keep.X, wa.Right - Width)), Math.Max(wa.Top, Math.Min(keep.Y, wa.Bottom - Height)));
        }

        // ---------------- build ----------------

        private void BuildSimple()
        {
            string mode = null;
            try { if (File.Exists(ViewFile)) mode = File.ReadAllText(ViewFile).Trim(); } catch { }
            string[] args = Environment.GetCommandLineArgs();
            _advanced = Array.IndexOf(args, "--advanced") > 0 || (Array.IndexOf(args, "--simple") < 0 && mode == "advanced");

            _simple = new Panel { Location = Point.Empty, Size = new Size(780, 600), BackColor = Bg, Visible = false };
            EventHandler updBack = delegate { if (_updOn && !_advanced && (_updPop == null || _updPop.IsDisposed || !_updPop.Visible)) PlaceUpdCard(); };
            Resize += updBack; VisibleChanged += updBack;
            Controls.Add(_simple);

            foreach (string t in new[] { "Clock", "Temp", "Power", "Limited by" })
            {
                var p = new Panel { BackColor = Card, Size = new Size(140, 68) };
                p.Controls.Add(new Label { Text = t.ToUpperInvariant(), ForeColor = Dim, Font = UiScale.F("Segoe UI", 9.5f, FontStyle.Bold), Location = new Point(10, 7), AutoSize = true });
                var v = new Label { Text = "—", ForeColor = Txt, Font = t == "Limited by" ? UiScale.F("Segoe UI Semibold", 11f) : STile, Location = new Point(9, 30), Size = new Size(120, 34), AutoEllipsis = true };
                p.Controls.Add(v); _sTile[t] = v; _sTiles.Add(p); _simple.Controls.Add(p); Round(p, 12);
            }
            _sView = ViewSwitch(Point.Empty, new Size(164, 68)); _simple.Controls.Add(_sView);
            if (Array.IndexOf(args, "--opensettings") > 0)   // debug: open the settings window 3 s after start (for screenshots)
            {
                var t = new Timer { Interval = 3000 };
                t.Tick += delegate
                {
                    t.Stop();
                    using (var bm = new Bitmap(Width, Height)) { DrawToBitmap(bm, new Rectangle(Point.Empty, Size)); bm.Save(Path.Combine(_dir, "main-shot.png")); }
                    ShowSettings();
                };
                Shown += delegate { t.Start(); };
            }
            if (Array.IndexOf(args, "--toggleview") > 0)   // debug: switch the view 4 s after start (renders both paths)
            {
                var t = new Timer { Interval = 4000 };
                t.Tick += delegate { t.Stop(); SetView(!_advanced); };
                Shown += delegate { t.Start(); };
            }

            // 1 · learn
            _sCard1 = SCard("STEP 1", "Learn your GPU");
            _s1Note = SNote("About 7 minutes of 3D load: records the clock, voltage and power your GPU really runs at.");
            _s1Go = SBtn("Profile my GPU", Accent); _s1Go.Click += delegate { StartProfile(); };
            _s1Stop = SBtn("Stop", Line); _s1Stop.Click += delegate { StopProfile("Stopped."); };
            _s1Status = SNote(""); _s1Status.ForeColor = Txt;
            _sCard1.Controls.AddRange(new Control[] { _s1Note, _s1Go, _s1Stop, _s1Status });

            // 2 · scan
            _sCard2 = SCard("STEP 2", "Find your best settings");
            _s2Note = SNote("Tests lower voltages under a load that checks every result (about 5-12 minutes per voltage; stop and continue any time).");
            _s2Go = SBtn("Start scan", Accent); _s2Go.Click += delegate { StartScan(true); };
            _s2Stop = SBtn("Stop", Line); _s2Stop.Click += delegate { if (_scan != null) { _scan.Stop(); _lblScan.Text = "Stopping…"; } };
            _sProg = new Panel { BackColor = Card, Size = new Size(400, 10) };
            typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(_sProg, true, null);
            _sProg.Paint += PaintProgress;
            _s2Count = new Label { ForeColor = Dim, Font = SFont, AutoSize = true, BackColor = Color.Transparent };
            _s2Status = SNote(""); _s2Status.ForeColor = Txt;
            _sCard2.Controls.AddRange(new Control[] { _s2Note, _s2Go, _s2Stop, _sProg, _s2Count, _s2Status });

            // 3 · choose
            _sCard3 = SCard("STEP 3", "Choose a setting");
            _s3Note = SNote("After the scan, three proven settings appear here: pick one, switch or go back to stock any time.");
            _sCard3.Controls.Add(_s3Note);
            _s3Manual = ManualButton(SBtn(ManualOn, Line)); _sCard3.Controls.Add(_s3Manual);
            string[] names = { "Same speed, less power", "Best efficiency", "Most performance" };
            for (int i = 0; i < 3; i++)
            {
                var o = _sOpt[i] = new SimpleOption();
                o.Box = new Panel { BackColor = Inner, Size = new Size(220, 150) };
                o.Title = new Label { Text = names[i].ToUpperInvariant(), ForeColor = Dim, Font = SStep, AutoSize = true, BackColor = Color.Transparent };
                o.Value = new Label { Text = "—", ForeColor = Txt, Font = SValue, AutoSize = true, BackColor = Color.Transparent };
                o.Sub = new Label { Text = "", ForeColor = Dim, Font = SFont, BackColor = Color.Transparent };
                o.Go = SBtn("Apply", Line);
                SimpleOption me = o;
                o.Go.Click += delegate { if (me.Pick != null && !me.Active) UseResult(me.Pick); };
                o.Box.Controls.AddRange(new Control[] { o.Title, o.Value, o.Sub, o.Go });
                o.Box.Paint += delegate(object s, PaintEventArgs e) { PaintOptionBorder(me, e.Graphics); };
                Round(o.Box, 10);
                _sCard3.Controls.Add(o.Box);
            }
            _s3Reset = SBtn("Reset to stock", Line); _s3Reset.Click += delegate { ResetCurve(); };
            _s3Auto = new CheckBox { Text = "Reapply at startup / wake", AutoSize = true, ForeColor = Txt, Font = SFont, BackColor = Color.Transparent };
            _s3Auto.CheckedChanged += delegate { if (_chkAuto.Checked != _s3Auto.Checked) _chkAuto.Checked = _s3Auto.Checked; };   // the real one does the work (startup task); SimpleTick mirrors it back
            _s3Foot = SNote(S3FootText);
            _sCard3.Controls.AddRange(new Control[] { _s3Reset, _s3Auto, _s3Foot });
            BuildSimpleGame();
        }

        private Panel SCard(string step, string title)
        {
            var p = new Panel { BackColor = Card, Size = new Size(748, 200) };
            p.Controls.Add(new Label { Text = step, ForeColor = Accent, Font = SStep, AutoSize = true, BackColor = Color.Transparent });
            p.Controls.Add(new Label { Text = title, ForeColor = Txt, Font = STitle, AutoSize = true, BackColor = Color.Transparent });
            _simple.Controls.Add(p); Round(p, 12);
            return p;
        }
        private Label SNote(string t) { return new Label { Text = t, ForeColor = Dim, Font = SFont, BackColor = Color.Transparent }; }
        private Button SBtn(string t, Color c)
        {
            Button b = Btn(t, Point.Empty, 80, c);
            b.Font = SBold;
            return b;
        }

        // ---------------- layout ----------------

        private int S(int v) { return (int)Math.Round(v * _k); }

        private static int Fit(Label l, int w, int minLines)
        {
            l.Width = w;
            string t = string.IsNullOrEmpty(l.Text) ? "Ag" : l.Text;
            int h = TextRenderer.MeasureText(t, l.Font, new Size(w, int.MaxValue), TextFormatFlags.WordBreak).Height;
            l.Height = Math.Max(h, l.Font.Height * minLines) + 2;
            return l.Height;
        }

        private void SizeButton(Button b)
        {
            b.Height = S(36);
            b.Width = TextRenderer.MeasureText(b.Text, b.Font).Width + S(36);
        }

        /// <summary>Stacks the Simple view from measured sizes and makes the window exactly that big.</summary>
        private void SimpleLayout(bool tight = false)
        {
            if (_simple == null || _advanced) return;   // (Visible reads false until the window is shown)
            int pad = S(tight ? 8 : 14), gap = S(tight ? 5 : 10), cpad = S(tight ? 10 : 16), W = S(840);
            int inner = W - 2 * pad;

            // tile row + view switch
            int sw = S(170), th = S(64);
            int tw = (inner - sw - 4 * S(8)) / 4, x = pad;
            foreach (Panel p in _sTiles) { p.SetBounds(x, pad, tw, th); p.Controls[1].Width = tw - S(14); x += tw + S(8); }
            _sView.SetBounds(x, pad, inner - (x - pad), th);
            int bw = (_sView.Width - S(24)) / 2;
            Button[] pair = _viewButtons.Last();
            pair[0].SetBounds(S(10), S(32), bw, S(28)); pair[1].SetBounds(S(14) + bw, S(32), bw, S(28));
            int y = pad + th + gap;

            // card 1
            int cw = inner - 2 * cpad;
            y = LayCard(_sCard1, y, pad, inner, cpad, delegate(int cy)
            {
                _s1Note.Visible = !tight;   // short screen: the fixed description goes, the status stays
                if (!tight) { Fit(_s1Note, cw, 1); _s1Note.Location = new Point(cpad, cy); cy = _s1Note.Bottom + gap; }
                SizeButton(_s1Go); SizeButton(_s1Stop);
                _s1Go.Location = new Point(cpad, cy); _s1Stop.Location = new Point(_s1Go.Right + S(8), cy);
                int sx = _s1Stop.Right + S(14);
                Fit(_s1Status, cw - (sx - cpad), 1);
                _s1Status.Location = new Point(sx, cy + Math.Max(0, (_s1Go.Height - _s1Status.Height) / 2));
                return Math.Max(_s1Go.Bottom, _s1Status.Bottom);
            }) + gap;

            // card 2
            y = LayCard(_sCard2, y, pad, inner, cpad, delegate(int cy)
            {
                _s2Note.Visible = !tight;
                if (!tight) { Fit(_s2Note, cw, 1); _s2Note.Location = new Point(cpad, cy); cy = _s2Note.Bottom + gap; }
                SizeButton(_s2Go); SizeButton(_s2Stop);
                _s2Go.Location = new Point(cpad, cy); _s2Stop.Location = new Point(_s2Go.Right + S(8), cy);
                int px = _s2Stop.Right + S(16);
                _s2Count.Location = new Point(cpad + cw - _s2Count.Width, cy + (_s2Go.Height - _s2Count.Height) / 2);
                _sProg.SetBounds(px, cy + (_s2Go.Height - S(10)) / 2, Math.Max(S(60), _s2Count.Left - S(12) - px), S(10));
                cy = _s2Go.Bottom + gap;
                Fit(_s2Status, cw, 1); _s2Status.Location = new Point(cpad, cy);
                return _s2Status.Bottom;
            }) + gap;

            // card 3
            y = LayCard(_sCard3, y, pad, inner, cpad, delegate(int cy)
            {
                bool any = _sOpt.Any(o => o.Pick != null);
                string mt = _s3Manual.Text; _s3Manual.Text = ManualOn; SizeButton(_s3Manual); _s3Manual.Text = mt;   // always the longer name's width
                _s3Manual.Location = new Point(cpad + cw - _s3Manual.Width, cpad - S(2));
                _s3Note.Visible = !any;
                foreach (SimpleOption o in _sOpt) o.Box.Visible = any;
                if (!any) { Fit(_s3Note, cw, 1); _s3Note.Location = new Point(cpad, cy); cy = _s3Note.Bottom + gap; }
                else
                {
                    int ow = (cw - 2 * S(10)) / 3, ip = S(14), oh = 0;
                    foreach (SimpleOption o in _sOpt)
                    {
                        int oy = ip;
                        o.Title.Location = new Point(ip, oy); oy = o.Title.Bottom + S(6);
                        o.Value.Location = new Point(ip - S(2), oy); oy = o.Value.Bottom + S(2);
                        Fit(o.Sub, ow - 2 * ip, 2); o.Sub.Location = new Point(ip, oy); oy = o.Sub.Bottom + S(8);
                        SizeButton(o.Go); o.Go.Width = ow - 2 * ip; o.Go.Location = new Point(ip, oy);
                        oh = Math.Max(oh, o.Go.Bottom + ip);
                    }
                    for (int i = 0; i < 3; i++) _sOpt[i].Box.SetBounds(cpad + i * (ow + S(10)), cy, ow, oh);
                    cy += oh + gap;
                }
                SizeButton(_s3Reset);
                _s3Reset.Location = new Point(cpad, cy);
                _s3Auto.Location = new Point(_s3Reset.Right + S(16), cy + (_s3Reset.Height - _s3Auto.Height) / 2);
                int gx = cpad + cw; foreach (Button b in new[] { _s3Compare, _s3Bench, _s3Stress }) { SizeButton(b); gx -= b.Width; b.Location = new Point(gx, cy); gx -= S(8); }
                cy = _s3Reset.Bottom + gap;
                _s3Foot.Location = new Point(cpad, cy);
                return cy + Fit(_s3Foot, cw, 1);
            });

            int h = y + pad;
            _simple.SetBounds(0, 0, W, h);
            // A short screen (1080p at 150 %): lay it out again with tighter spacing so it fits (no scrolling)
            int maxH = UiScale.Area(this).Height - (Height - ClientSize.Height);
            if (!tight && h > maxH) { SimpleLayout(true); return; }
            Size want = new Size(W, h);
            if (ClientSize != want)
            {
                MinimumSize = Size.Empty; MaximumSize = Size.Empty;
                ClientSize = want;
                MinimumSize = MaximumSize = Size;   // Simple: the window is exactly its content
                // it grows downwards when the results come in (after it was centred): keep its bottom on the screen
                Rectangle wa = UiScale.Area(this);
                if (Bottom > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);
            }
        }

        /// <summary>Places one card: its step label and title, then the body (returns its bottom); returns the card's bottom.</summary>
        private int LayCard(Panel card, int y, int x, int w, int cpad, Func<int, int> body)
        {
            Control step = card.Controls[0], title = card.Controls[1];
            step.Location = new Point(cpad, cpad - S(4));
            title.Location = new Point(cpad - S(2), step.Bottom);
            int bottom = body(title.Bottom + S(8));
            card.SetBounds(x, y, w, bottom + cpad);
            return card.Bottom;
        }

        // ---------------- paint ----------------

        private void PaintProgress(object sender, PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, _sProg.Width - 1, _sProg.Height - 1);
            using (var path = RoundRect(r, r.Height / 2)) using (var b = new SolidBrush(Line)) g.FillPath(b, path);
            int fw = (int)(r.Width * Math.Max(0, Math.Min(1, _sProgValue)));
            if (fw >= r.Height)
                using (var path = RoundRect(new Rectangle(0, 0, fw, r.Height), r.Height / 2)) using (var b = new SolidBrush(_sProgDone ? Good : Accent)) g.FillPath(b, path);
        }

        private void PaintOptionBorder(SimpleOption o, Graphics g)
        {
            if (!o.Active) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundRect(new Rectangle(1, 1, o.Box.Width - 3, o.Box.Height - 3), S(9))) using (var pen = new Pen(Good, S(2))) g.DrawPath(pen, path);
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ---------------- refresh ----------------

        /// <summary>Called by the main timer: live tiles, the step texts and buttons (mirrored from the full lab), the options.</summary>
        private void SimpleTick(Sample s)
        {
            if (_simple == null || _advanced) return;   // (Visible reads false until the window is shown)
            bool relayout = false;
            if (s != null)
            {
                _sTile["Clock"].Text = s.CoreMhz > 0 ? s.CoreMhz + " MHz" : "—";   // 0 = GPU asleep (laptop idle) (audit F-24)
                _sTile["Temp"].Text = s.TempC > 0 ? s.TempC + " °C" : "—";
                int memC = _lastMemC;   // memory junction, on cards that report it (read once per tick in Tick)
                Label th = (Label)_sTile["Temp"].Parent.Controls[0];
                string head = memC > 0 ? "TEMP · MEM " + memC + " °C" : "TEMP";
                if (th.Text != head) th.Text = head;
                th.ForeColor = memC >= MemScan.MemPauseC ? Accent : memC >= MemScan.MemPauseC - 10 ? Warn : Dim;   // as in Advanced and the guide
                _sTile["Temp"].ForeColor = s.TempC >= _pauseC ? Accent : s.TempC >= _pauseC - 10 ? Warn : Txt;
                _sTile["Power"].Text = s.PowerW.ToString("F0") + " W";
                _sTile["Limited by"].Text = LimitText(s);
            }
            relayout |= Mirror(_s1Status, _blocked ?? (_lblProfile.Text.Length > 0 ? _lblProfile.Text : _typicalMhz > 0 ? UsualText() : "Not profiled yet."));
            relayout |= MirrorButton(_s1Go, _btnProfile, _typicalMhz > 0 && _btnProfile.Text == "Profile my GPU" ? "Profile again" : null)
                      | MirrorButton(_s1Stop, _btnStopProfile, null);

            bool scanning = _scan != null && _scan.Running;
            int total = _plan.Count(p => p.Scheduled), tested = _plan.Count(p => p.Scheduled && p.Finished), cold = _plan.Count(p => p.Finished && p.ColdDue);
            bool fin = total > 0 && tested == total && cold == 0;
            // the full lab's idle text is its own description: say where the scan stands instead
            string scanText = _blocked ?? (_typicalMv <= 0 ? "Profile your GPU first: the scan is planned around the voltage it really runs at."
                : scanning || _lblScan.Text != ScanIdleText ? _lblScan.Text
                : fin && GamesDue() ? "Scan finished. Continue also measures what each setting runs at in light and heavy games (about 2 minutes)."
                : fin ? "Scan finished: every voltage tested and cold-checked."
                : tested == total && total > 0 ? "Every voltage is tested; Continue runs the cold checks (about 2 minutes each: the GPU cools down before every one)."
                : tested > 0 ? "Paused. Continue picks up where it stopped." : "Not started yet.");
            relayout |= Mirror(_s2Status, scanText);
            _s2Status.ForeColor = scanning ? Txt : Dim;
            relayout |= MirrorButton(_s2Go, _btnScan, null) | MirrorButton(_s2Stop, _btnStopScan, null);
            double v = total == 0 ? 0 : (tested - 0.5 * cold) / total;
            string count = total == 0 ? "" : fin ? "All " + total + " voltages done" : tested + " of " + total + " tested" + (cold > 0 ? " · " + cold + " cold checks due" : "");
            if (_s2Count.Text != count) { _s2Count.Text = count; relayout = true; }
            if (Math.Abs(v - _sProgValue) > 1e-6 || fin != _sProgDone) { _sProgValue = v; _sProgDone = fin; _sProg.Invalidate(); }

            Smart.Pick[] picks = { Smart.SameSpeed(_plan, Usual.RefMhz, MarginMhz), Smart.BestEfficiency(_plan, MarginMhz), Smart.MaxOc(_plan, MarginMhz) };
            SavedCurve on = AppliedLabCurve();
            string sig = string.Join("|", picks.Select(p => p == null ? "-" : p.Mv + "/" + p.Mhz).ToArray()) + "|" + (on == null ? "" : on.Mv + "/" + on.Mhz + "/" + on.Margin + "/" + on.Lowered.Count) + "|" + Usual.RefMv + "/" + Usual.RefMhz + "|" + MarginMhz + "|" + _chkPoints.Checked + "|" + LabBusy;
            sig += "|" + string.Join("|", new Smart.Pick[] { null }.Concat(picks).Select(p => { GameClocks g = Game(p); return g == null ? "-" : g.LightMhz + "/" + g.HeavyMhz + "/" + g.LightW; }).ToArray());
            if (sig != _sSig)
            {
                _sSig = sig; relayout = true;
                for (int i = 0; i < 3; i++)
                {
                    SimpleOption o = _sOpt[i]; Smart.Pick p = picks[i];
                    o.Pick = p;
                    o.Active = IsApplied(p, on);   // same point, margin and hand-lowered points: Apply would change nothing
                    o.Value.Text = p == null ? "—" : p.Mhz + " MHz @ " + p.Mv + " mV";
                    o.Sub.Text = p != null ? OptionGain(p) : i == 0 && picks[1] != null && _typicalMhz > 0 ? "No voltage passed your " + (Usual.HeavyCounts ? "stock" : "usual") + " clock\nplus the safety margin." : "No result for this yet.";
                    o.Go.Text = o.Active ? "✓ Active" : "Apply";
                    o.Go.Enabled = p != null && !LabBusy && _blocked == null;
                    o.Go.BackColor = o.Active ? Color.FromArgb(30, 120, 56) : i == 0 ? Accent : Line;
                    o.Go.FlatAppearance.MouseOverBackColor = o.Go.FlatAppearance.MouseDownBackColor = o.Active ? Good : i == 0 ? AccentHover : Hover;
                    o.Box.Invalidate();
                }
            }
            _s3Reset.Enabled = _btnReset.Enabled && !scanning;
            // a raised safety margin is a choice made in Settings: show it where the options are
            SavedCurve hand = AppliedManual();
            string foot = (hand != null ? "Manual overclock on: " + SettingText(hand) + ". " : "") + S3FootText + (MarginMhz != Search.DefaultMarginMhz ? " Safety margin: " + MarginMhz + " MHz (Settings)." : "")
                + (picks.Any(p => p != null) ? Game(null) != null ? string.Format(" At stock: light games {0} MHz @ {1} mV, heavy games {2} MHz @ {3} mV.", Game(null).LightMhz, Game(null).LightMv, Game(null).HeavyMhz, Game(null).HeavyMv) : CompareNote(picks[2]) : "") + LastCompare();
            if (_s3Foot.Text != foot) { _s3Foot.Text = foot; relayout = true; }
            if (_s3Auto.Checked != _chkAuto.Checked) _s3Auto.Checked = _chkAuto.Checked;
            _s3Auto.Enabled = _chkAuto.Enabled;
            if (relayout) SimpleLayout();
        }

        /// <summary>"same clock · about 23 % less power" against the stock GPU (UsualLoad.RefMhz).</summary>
        private string OptionGain(Smart.Pick p)
        {
            UsualLoad u = Usual; GameClocks g = Game(p), at = Game(null); bool real = g != null && at != null && at.LightW > 0;
            // measured in the light load where there is a measurement, else the rough estimate
            double pw = real ? (double)g.LightW / at.LightW : Smart.PowerVs(p.Mv, p.Mhz, u.RefMv, u.RefMhz);
            int dMhz = p.Mhz - u.RefMhz;
            string clock = dMhz == 0 ? (u.HeavyCounts ? "stock clock, heavy load" : "your usual clock") : dMhz.ToString("+0;-0") + " MHz vs " + (u.HeavyCounts ? "stock, heavy load" : "usual");
            if (pw <= 0) return clock;
            int dPw = (int)Math.Round((pw - 1) * 100);
            if (real && Math.Abs(dPw) < 2) dPw = 0;   // the reading's own wobble
            return clock + "\n" + (dPw == 0 ? "same power" : "about " + Math.Abs(dPw) + " % " + (dPw < 0 ? "less" : "more") + " power")
                + (g == null ? "" : string.Format("\nLight games: {0} MHz @ {1} mV\nHeavy games: {2} MHz @ {3} mV", g.LightMhz, g.LightMv, g.HeavyMhz, g.HeavyMv));
        }

        private static bool Mirror(Label l, string text)
        {
            if (l.Text == text) return false;
            l.Text = text; return true;
        }

        private static bool MirrorButton(Button mine, Button full, string text)
        {
            text = text ?? full.Text;
            bool changed = mine.Text != text;
            if (changed) mine.Text = text;
            mine.Enabled = full.Enabled;
            return changed;
        }
    }

    /// <summary>A flat button without Windows' focus / default-button frame (the striped or white outline it drew on the
    /// focused button). Keyboard use still works; the frame just doesn't fit the flat look.</summary>
    internal sealed class FlatButton : Button
    {
        protected override bool ShowFocusCues { get { return false; } }
        public override void NotifyDefault(bool value) { base.NotifyDefault(false); }
    }
}
