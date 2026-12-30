using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    internal sealed partial class LabForm : Form
    {
        // A calm, high-contrast palette (soft surfaces, bright secondary text).
        static readonly Color Bg = Color.FromArgb(13, 15, 20), Card = Color.FromArgb(23, 26, 33), Line = Color.FromArgb(44, 49, 62),
            Txt = Color.FromArgb(236, 238, 242), Dim = Color.FromArgb(152, 158, 171), Accent = Color.FromArgb(225, 29, 72),
            Good = Color.FromArgb(48, 209, 88), Warn = Color.FromArgb(255, 176, 32), Blue = Color.FromArgb(64, 156, 255);

        private readonly Nvml _nvml = new Nvml();
        private readonly Timer _timer = new Timer { Interval = 500 };
        private readonly Timer _guard = new Timer { Interval = CurveStore.GuardSeconds * 1000 };   // crash-guard window after Apply
        private CheckBox _chkAuto, _chkAuto2;
        private bool _autoInScan;   // the reapply tick box shows next to the results (its twin), not in the curve card
        private string _savedNote = "";
        private bool _chkBusy;
        private readonly string _dir = LabPaths.Dir;
        private Journal _journal;

        private List<CurvePoint> _curve;
        private List<ScanPoint> _plan = new List<ScanPoint>();
        private readonly List<Sample> _history = new List<Sample>();   // live dots on the chart (last 2 min)
        private Sample _last;
        private int _typicalMv, _typicalMhz, _heavyMv, _heavyMhz;   // the profile's full and heavy phase (UsualLoad)

        // profile run
        private List<Phase> _phases; private int _phaseIdx = -1; private DateTime _phaseStart; private GlLoad _load;

        private readonly Dictionary<string, Label> _tile = new Dictionary<string, Label>(), _tileHead = new Dictionary<string, Label>();
        private void TileHead(string tile, string text) { if (_tileHead[tile].Text != text) _tileHead[tile].Text = text; }
        private Panel _chart;
        private Label _lblProfile, _lblCurve, _lblScan, _lblReco;
        private Button _btnProfile, _btnStopProfile, _btnScan, _btnApply, _btnReset, _btnStopScan, _btnRestart, _btnUseSame, _btnUseBest, _btnUseMax;
        private ScanEngine _scan;
        private bool _scanWasRunning, _profWasRunning;
        private Tray _tray;
        private static Font ChartFont = UiScale.F("Segoe UI", 10f), ChartBold = UiScale.F("Segoe UI", 10f, FontStyle.Bold), HeaderFont = UiScale.F("Segoe UI", 9f, FontStyle.Bold),
            TitleFont = UiScale.F("Segoe UI", 10f, FontStyle.Bold);   // card and window titles: one shared font, not one per window (audit F-16)
        private static readonly Color Hover = Color.FromArgb(60, 66, 82), AccentHover = Color.FromArgb(240, 60, 98);

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { }   // dark title bar (Windows 10 2004+ / 11)
        }

        private static readonly Color GridLine = Color.FromArgb(49, 51, 55);   // the dark list theme's column line
        /// <summary>Rounded corners for a card / button, kept through resizes and DPI scaling.</summary>
        private static void Round(Control c, int radius96)
        {
            EventHandler set = delegate
            {
                int radius = Math.Max(1, UiScale.S(radius96));   // too big for a control not scaled yet: set by its first SizeChanged
                if (c.Width < radius * 2 || c.Height < radius * 2) return;
                int d = radius * 2;
                using (var p = new GraphicsPath())
                {
                    p.AddArc(0, 0, d, d, 180, 90); p.AddArc(c.Width - d, 0, d, d, 270, 90);
                    p.AddArc(c.Width - d, c.Height - d, d, d, 0, 90); p.AddArc(0, c.Height - d, d, d, 90, 90);
                    p.CloseFigure();
                    Region old = c.Region; c.Region = new Region(p);
                    if (old != null) old.Dispose();   // a replaced Region is not freed by WinForms (audit F-16)
                }
            };
            set(c, EventArgs.Empty);
            c.SizeChanged += set;
        }
        private const string ScanIdleText = "Tests voltages below your usual full-load voltage, raising the clock step by step under an error-checking load. Progress is saved before each step, so after a crash it carries on from there.";
        private readonly bool _dry = Array.IndexOf(Environment.GetCommandLineArgs(), "--dryscan") > 0;
        private NumericUpDown _numMv, _numMhz, _numMax;
        private Label _lblMax, _lblMaxUnit, _lblPl, _lblPlUnit;
        private NumericUpDown _numPl;
        private Button _btnPl;
        private int _plDefaultMw, _plMinMw, _plMaxMw;   // 0 = this GPU's power limit can't be changed (controls hidden)
        private int _maxAbove = LabSettings.LoadMaxAboveStockMhz();   // the user's scan ceiling, MHz above stock
        private int _rangeMin, _rangeMax;                             // the driver's own core offset range (0,0 = unknown)
        private int _pauseC = 80;                                     // this GPU's "getting too hot" point
        private string _blocked, _gpuNote;
        private Panel _cardProf, _cardCurve, _cardScan;
        private Label _lblProfNote, _lblFlat, _lblMvArrow, _lblMhzUnit, _lblUndo;
        private Button _btnRead, _btnInfo;
        private ListView _lvPhases, _lvScan;

        private readonly bool _toTray;   // opened by Windows at sign-in (TrayTask): laid out and filled unseen, then only the tray icon
        protected override bool ShowWithoutActivation { get { return _toTray; } }

        public LabForm(bool toTray = false)
        {
            _toTray = toTray; if (toTray) Opacity = 0;
            Text = LabPaths.AppName;
            // Everything stored is tied to one physical GPU: check before any of it is read (BuildUi loads the saved curve).
            if (!_nvml.Ok) _blocked = "The NVIDIA sensors (NVML) can't be read on this PC, so nothing can be measured or checked. Is an NVIDIA GPU with its driver installed?";
            else if (_nvml.Count > 1) _blocked = "This PC has " + _nvml.Count + " NVIDIA GPUs. The lab can only tune a PC with one NVIDIA GPU for now, so it changes nothing here.";
            else { _gpuNote = LabPaths.BindGpu(_nvml.Identity); _pauseC = _nvml.PauseAtC(); }
            BackColor = Bg; ForeColor = Txt; Font = UiScale.F("Segoe UI", 9f);
            ClientSize = new Size(1240, 800); StartPosition = FormStartPosition.CenterScreen; MinimumSize = new Size(1100, 720);
            DoubleBuffered = true;
            _journal = new Journal(_dir, _dry);
            SuspendLayout();
            AutoScaleDimensions = UiScale.Dims;
            AutoScaleMode = AutoScaleMode.Dpi;     // layout is in 96-dpi pixels; scaled by UiScale.K like the fonts
            BuildUi();
            // names for screen readers: the number boxes have no label of their own (audit F-23)
            _numMv.AccessibleName = "Flat curve voltage (mV)"; _numMhz.AccessibleName = "Flat curve clock (MHz)";
            _numMargin.AccessibleName = "Safety margin (MHz)"; _numPl.AccessibleName = "Power limit (percent)";
            _numMax.AccessibleName = "Try up to this far above stock (MHz)";
            _chart.AccessibleName = "Voltage and clock chart";
            foreach (Control c in Controls) _advControls.Add(c);   // everything so far is the Advanced view
            BuildSimple();
            ResumeLayout(false);
            _timer.Tick += delegate { FollowScreen(); Tick(); };
            ResizeBegin += delegate { _moving = true; }; ResizeEnd += delegate { _moving = false; FollowScreen(); };
            Resize += delegate { FitToWindow(); };
            Load += delegate
            {
                _scanTop0 = _cardScan.Top; _clientH0 = _designH = UiScale.S(800); _curveH0 = _cardCurve.Height;   // scaled by now: Relayout compares against these. 800, not ClientSize: Windows cuts a window at the screen height                // After DPI scaling: ListView columns don't scale, and wrapped notes must stay inside their card.
                foreach (ListView lv in new[] { _lvPhases, _lvScan })
                {
                    foreach (ColumnHeader c in lv.Columns) c.Width = UiScale.S(c.Width);
                    FitColumns(lv);
                }
                foreach (Control card in Controls)
                    foreach (Control c in card.Controls)
                        if (c is Label && !c.AutoSize && c.Right > card.ClientSize.Width - 8) c.Width = card.ClientSize.Width - 8 - c.Left;
                // WinForms scales the size of a label twice when the label has no font of its own
                _updText.Size = new Size(UiScale.S(332), UiScale.S(34)); _updClose.Size = new Size(UiScale.S(20), UiScale.S(20));
                Relayout();
                _advClient = new Size(UiScale.S(1240), _designH); _advMin = MinimumSize;
                CaptureFit();
                ApplyView();
            };
            Shown += delegate { StartOutsideWatch(); ReadCurve(); LoadProfile(); PrefillSafe(); RecoverFromCrash(RebuildPlan()); RecoverMemoryCrash(); RefreshScanList(); Relayout(); if (_savedNote.Length > 0) { _lblCurve.Text = "Reapply was switched off: " + _savedNote; SimpleNotice("Reapply at startup / wake was switched off: " + _savedNote); } _timer.Start();
                InitPower(); Relayout();
                if (_gpuNote != null) _lblScan.Text = _gpuNote;
                if (_blocked != null) { _lblCurve.Text = _blocked; _lblScan.Text = _blocked; }
                else if (!string.IsNullOrEmpty(_nvml.Name)) Text = LabPaths.AppName + " " + Updater.Text(Updater.Current) + " — " + _nvml.Name;
                StartUpdateCheck();
                InitOverlay();
                if (_toTray) { _tray.Start(); Opacity = 1; }
                OneLab.Listen(this, () => { _tray.Restore(); TopMost = true; TopMost = false; }, () => { if (LabBusy || MemScanRunning) _tray.Restore(); else Close(); });
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--profile") > 0) StartProfile();
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--autoscan") > 0) StartScan(false);
                int oo = Array.IndexOf(Environment.GetCommandLineArgs(), "--openoptions");   // debug: pictures of both options windows
                if (oo > 0) { ShowScanOptions(this); OpenMemory(); if (_memForm != null) { System.IO.File.Delete(System.IO.Path.Combine(_dir, "scan-options-shot.png")); System.IO.File.Move(System.IO.Path.Combine(_dir, "options-shot.png"), System.IO.Path.Combine(_dir, "scan-options-shot.png")); ShowMemOptions(); } }
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--memory") > 0)   // debug: open the memory window (+ --memscan: start its scan)
                {
                    OpenMemory();
                    if (_memForm != null && Array.IndexOf(Environment.GetCommandLineArgs(), "--memscan") > 0) StartMemScan();
                }   // with --profile: does nothing yet, FinishProfile starts it
                int ca = Array.IndexOf(Environment.GetCommandLineArgs(), "--closeafter");   // debug: close the window after N seconds
                int caS;
                if (ca > 0 && ca + 1 < Environment.GetCommandLineArgs().Length && Inv.TryInt(Environment.GetCommandLineArgs()[ca + 1], out caS) && caS > 0)
                { var ct = new Timer { Interval = 1000 * caS }; ct.Tick += delegate { ct.Stop(); Close(); }; ct.Start(); }
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--shot") > 0)
                {
                    // Debug: save the window to lab-shot.png every 10 s (works with the screen locked) + a status line.
                    var st = new Timer { Interval = 10000 };
                    st.Tick += delegate
                    {
                        try
                        {
                            using (var bmp = new Bitmap(Width, Height)) { DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height)); bmp.Save(Path.Combine(_dir, "lab-shot.png")); }
                            Form mf = _memForm;
                            if (mf != null && !mf.IsDisposed && mf.Visible)
                                using (var bmp = new Bitmap(mf.Width, mf.Height)) { mf.DrawToBitmap(bmp, new Rectangle(0, 0, mf.Width, mf.Height)); bmp.Save(Path.Combine(_dir, "mem-shot.png")); }
                            File.AppendAllText(Path.Combine(_dir, "lab-log.txt"), DateTime.Now.ToString("HH:mm:ss") + " " + _lblProfile.Text + " | load=" +
                                (_load == null ? "none" : (_load.Error ?? "ok") + " frames=" + _load.Frames + " " + _load.Renderer) + "\r\n");
                        }
                        catch { }
                    };
                    st.Start();
                }
            };
            Icon = AppIcon.Make(32);
            _tray = new Tray(this, AppIcon.Make(SystemInformation.SmallIconSize.Width));
            _tray.Restored += delegate
            {
                FollowScreen();   // opened in the tray at sign-in, then a TV became the screen
                if (_memForm != null && !_memForm.IsDisposed && !_memForm.Visible) { _memForm.Show(this); _memForm.Activate(); }
                if (_updOn && !_advanced) PlaceUpdCard();   // the update pop-up comes back with the lab (audit F-18)
            };
            // Sleep or logoff inside the 60 s crash-guard window is not a crash: without this the wake reapply found the
            // marker, switched reapply off and left the GPU stock (audit F-10). Raised on another thread: file only.
            Microsoft.Win32.PowerModeChangedEventHandler onPower = delegate(object o, Microsoft.Win32.PowerModeChangedEventArgs e)
            {
                if (e.Mode == Microsoft.Win32.PowerModes.Suspend && _guard.Enabled) CurveStore.ClearPending();
            };
            Microsoft.Win32.SessionEndingEventHandler onEnd = delegate { if (_guard.Enabled) CurveStore.ClearPending(); };
            Microsoft.Win32.SystemEvents.PowerModeChanged += onPower;
            Microsoft.Win32.SystemEvents.SessionEnding += onEnd;
            FormClosed += delegate
            {
                Microsoft.Win32.SystemEvents.PowerModeChanged -= onPower;
                Microsoft.Win32.SystemEvents.SessionEnding -= onEnd;
                _tray.Dispose();
                if (_updHide != null) { _updHide.Stop(); _updHide.Dispose(); _updHide = null; }   // audit F-19
            };
            FormClosing += delegate(object o, FormClosingEventArgs e)
            {
                if (_game != null && e.CloseReason != CloseReason.WindowsShutDown) { _closeAfterGame = true; _game.Stop(); e.Cancel = true; return; }   // it first puts the curve back
                if (_game != null) { _game.Stop(); if (_gameSwitch != null) _gameSwitch.EndNow(_game.StartsWithMode); }   // no time to wait: Windows is closing
                _closing = true;   // from here on, work queued by other threads (update, scan status) is dropped
                if (_overlay != null) _overlay.Dispose();   // before the sensors it reads
                // Let the scan write its STOP line and put the curve back before the window (or the process) goes:
                // a step left open in the journal would be read as a crash, i.e. a permanent false "unstable".
                if (_scan != null && _scan.Running) { _scan.Stop(); _scan.Join(12000); }
                if (_memScan != null && _memScan.Running) { _memScan.Stop(); _memScan.Join(15000); }
                if (_memScan != null && !_memScan.Running) RestoreAfterMemScan();   // the scan's Changed callback is dropped while closing
                _timer.Stop(); _phaseIdx = -1;
                if (_guard.Enabled) { _guard.Stop(); CurveStore.ClearPending(); }   // clean close: not a crash
                GuardSignal.Release();
                if (_load != null) { _load.Close(); _load = null; }
                CloseHeavy();
                RestoreAfterProfile();   // closed during a profile: after the load is gone
                _nvml.Dispose();
            };
        }

        // ---------------- UI ----------------
        private void BuildUi()
        {
            string[] tiles = { "Core", "Voltage", "Temp", "Power", "Load", "Memory", "Limited by" };
            int x = 12;
            for (int i = 0; i < tiles.Length; i++)
            {
                // 4-digit clocks and voltages need the room ("2722 MHz" was cut to "2722 M…"); temp and load stay short
                int w = i == tiles.Length - 1 ? 200 : tiles[i] == "Power" || tiles[i] == "Memory" ? 150
                      : tiles[i] == "Core" ? 146 : tiles[i] == "Voltage" ? 134 : tiles[i] == "Temp" ? 100 : 92;
                var p = new Panel { Location = new Point(x, 12), Size = new Size(w, 68), BackColor = Card };
                var head = new Label { Text = tiles[i].ToUpperInvariant(), ForeColor = Dim, Font = UiScale.F("Segoe UI", 9.5f, FontStyle.Bold), Location = new Point(10, 7), AutoSize = true };
                p.Controls.Add(head); _tileHead[tiles[i]] = head;
                var v = new Label { Text = "—", ForeColor = Txt, Font = UiScale.F("Segoe UI Semibold", i == tiles.Length - 1 ? 11f : 16f), Location = new Point(9, 30), Size = new Size(w - 14, 34), AutoEllipsis = true };
                p.Controls.Add(v); _tile[tiles[i]] = v; Controls.Add(p); Round(p, 12); x += w + 8;
            }

            var view = ViewSwitch(new Point(x, 12), new Size(1228 - x, 68)); Controls.Add(view);

            _chart = new Panel { Location = new Point(12, 92), Size = new Size(700, 416), BackColor = Card };
            Round(_chart, 12);
            typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(_chart, true, null);
            _chart.Paint += PaintChart;
            Controls.Add(_chart);
            BuildUpdateCard();

            // ---- Profile card
            var prof = _cardProf = CardPanel("1. LEARN YOUR GPU", new Point(724, 92), new Size(504, 232));
            _lblProfNote = Note("Runs its own 3D load (~7 min) and records what your GPU really does.", new Point(12, 34), 480, 17);
            prof.Controls.Add(_lblProfNote);
            _btnProfile = Btn("Profile my GPU", new Point(12, 70), 150, Accent); _btnProfile.Click += delegate { StartProfile(); };
            _btnStopProfile = Btn("Stop", new Point(168, 70), 70, Line); _btnStopProfile.Enabled = false; _btnStopProfile.Click += delegate { StopProfile("Stopped."); };
            prof.Controls.Add(_btnProfile); prof.Controls.Add(_btnStopProfile);
            _lblProfile = Note("", new Point(246, 74), 210, 20); _lblProfile.TextChanged += delegate { FitProfileText(); }; prof.Controls.Add(_lblProfile);
            _lvPhases = List(new Point(12, 104), new Size(480, 118), new[] { "Load", "Busy", "MHz", "mV", "W", "°C (max)", "Held back by" }, new[] { 66, 44, 48, 47, 38, 62, 150 });
            prof.Controls.Add(_lvPhases);

            // ---- Curve card
            var cur = _cardCurve = CardPanel("2. CURVE", new Point(724, 332), new Size(504, 176));
            _lblCurve = Note("", new Point(12, 34), 480, 54); cur.Controls.Add(_lblCurve);
            _lblFlat = Note("Flat curve at", new Point(12, 88), 80, 20); cur.Controls.Add(_lblFlat);
            _numMv = Num(new Point(92, 85), 1, 100000, 1); cur.Controls.Add(_numMv);   // real ranges come from the curve (SetRanges)
            _lblMvArrow = Note("mV →", new Point(160, 88), 40, 20); cur.Controls.Add(_lblMvArrow);
            _numMhz = Num(new Point(200, 85), 1, 100000, 1); _numMhz.Increment = 15; cur.Controls.Add(_numMhz);
            _lblMhzUnit = Note("MHz", new Point(268, 88), 40, 20); cur.Controls.Add(_lblMhzUnit);
            _btnApply = Btn("Apply", new Point(12, 120), 90, Accent); _btnApply.Click += delegate { ApplyFlat(); };
            _btnReset = Btn("Reset to stock", new Point(108, 120), 120, Line); _btnReset.Click += delegate { ResetCurve(); };
            _btnRead = Btn("Re-read", new Point(234, 120), 80, Line); _btnRead.Click += delegate { ReadCurve(); RecoverFromCrash(RebuildPlan()); RefreshScanList(); };
            _btnInfo = Btn("GPU info…", new Point(320, 120), 80, Line);
            _btnInfo.Click += delegate
            {
                // Read-only report (sensors, curve, the lab's own files): what to send when something looks wrong.
                // through Explorer: opens in the user's own text editor, not elevated like the lab (audit F-20)
                try { string file = LabInfo.Save(); System.Diagnostics.Process.Start(ExplorerExe, "\"" + file + "\""); }
                catch (Exception ex) { MessageBox.Show(this, "Could not write the report: " + ex.Message, LabPaths.AppName); }
            };
            cur.Controls.Add(_btnApply); cur.Controls.Add(_btnReset); cur.Controls.Add(_btnRead); cur.Controls.Add(_btnInfo);
            _btnManual = ManualButton(Btn(ManualOn, new Point(12, 160), 140, Line)); cur.Controls.Add(_btnManual);
            BuildMemoryRow(cur); BuildGameButton(cur);
            BuildPointsControls(cur);   // safety margin (flat-curve row) + point editor (LabForm.Points.cs)
            _lblUndo = Note("", new Point(320, 124), 130, 20); _lblUndo.Visible = false; cur.Controls.Add(_lblUndo);
            SavedCurve saved = CurveStore.Load();
            // The tick box IS the scheduled task (StartupTask): on = task installed for this exe, off = no task.
            bool auto = false;
            if (saved.Auto)
            {
                bool unsure; string taskExe = StartupTask.InstalledExe(out unsure), err = null;
                // exe was moved: point the task here. Not in a --shot preview (a test build elsewhere must never take the task).
                bool preview = Array.IndexOf(Environment.GetCommandLineArgs(), "--shot") > 0;
                // A failed query (schtasks busy or timed out) is not "no task": keep the setting as saved (audit F-07).
                auto = unsure || (taskExe != null && (preview || StartupTask.IsCurrent() || StartupTask.Install(out err)));
                if (!auto && !preview) { saved.Auto = false; if (taskExe != null) saved.Note = "the startup task could not be moved to this exe: " + err; CurveStore.Save(saved); }   // a preview never writes the owner's file
            }
            _chkAuto = new CheckBox { Text = "Reapply at startup / wake", Checked = auto, AutoSize = true, ForeColor = Txt, BackColor = Color.Transparent, Location = new Point(320, 122) };
            _chkAuto.CheckedChanged += delegate
            {
                if (_chkBusy) return;
                // No task and no gpu-curve.txt change on a PC the lab refuses, or while the memory window owns the GPU (audit F-03)
                if (_blocked != null || (_memForm != null && !_memForm.IsDisposed))
                {
                    _chkBusy = true; _chkAuto.Checked = !_chkAuto.Checked; _chkBusy = false;
                    Blocked();
                    return;
                }
                // Nor during a profile or scan: the task and the saved curve change when the GPU is idle (audit F-06)
                if (LabBusy)
                {
                    _chkBusy = true; _chkAuto.Checked = !_chkAuto.Checked; _chkBusy = false;
                    MessageBox.Show(this, "Wait until the profile / scan has finished.", "Reapply at startup / wake");
                    return;
                }
                if (_chkAuto.Checked)
                {
                    string err;
                    if (!StartupTask.Install(out err))
                    {
                        MessageBox.Show(this, "Could not create the startup task: " + err, "Reapply at startup / wake");
                        _chkBusy = true; _chkAuto.Checked = false; _chkBusy = false;
                        return;
                    }
                }
                else StartupTask.Remove();
                SavedCurve c = CurveStore.Load(); c.Auto = _chkAuto.Checked; if (c.Auto) c.Note = ""; CurveStore.Save(c);
            };
            cur.Controls.Add(_chkAuto);
            // Power limit (percent of the card's default, like the usual tuning tools). Shown only when the card lets it
            // be changed (InitPower); most laptop GPUs don't.
            _lblPl = Note("Power limit", new Point(12, 152), 70, 20); _lblPl.AutoSize = true;
            _numPl = Num(new Point(90, 149), 1, 1000, 100); _numPl.Increment = 1; _numPl.Width = 58;
            _lblPlUnit = Note("%", new Point(150, 152), 20, 20); _lblPlUnit.AutoSize = true;
            _btnPl = Btn("Set", new Point(170, 148), 50, Line); _btnPl.Click += delegate { SetPowerLimit(); };
            foreach (Control c in new Control[] { _lblPl, _numPl, _lblPlUnit, _btnPl }) { c.Visible = false; cur.Controls.Add(c); }
            _guard.Tick += delegate { _guard.Stop(); CurveStore.ClearPending(); GuardSignal.Release(); };   // marker first, then the signal (audit FB-02)
            _savedNote = saved.Note;

            // ---- Scanner card
            var scan = _cardScan = CardPanel("3. AUTO-TUNER", new Point(12, 520), new Size(1216, 268));
            _lvScan = List(new Point(12, 34), new Size(560, 222), new[] { "Voltage", "Stock MHz", "Stable MHz", "Gain", "MHz/mV", "State" }, new[] { 67, 76, 80, 49, 84, 180 }); _lvScan.ShowItemToolTips = true;
            scan.Controls.Add(_lvScan);
            _btnScan = Btn("Start scan", new Point(586, 34), 130, Accent); _btnScan.Click += delegate { StartScan(true); };
            _btnStopScan = Btn("Stop", new Point(722, 34), 70, Line); _btnStopScan.Enabled = false; _btnStopScan.Click += delegate { if (_scan != null) { _scan.Stop(); _lblScan.Text = "Stopping…"; } };
            _btnRestart = Btn("Start over", new Point(798, 34), 100, Line); _btnRestart.Click += delegate { RestartScan(); };
            scan.Controls.Add(_btnScan); scan.Controls.Add(_btnStopScan); scan.Controls.Add(_btnRestart);
            _lblMax = Note("Try up to: stock +", new Point(912, 34), 100, 20); _lblMax.AutoSize = true; scan.Controls.Add(_lblMax);
            _numMax = Num(new Point(1016, 31), 0, 5000, Math.Max(0, Math.Min(5000, _maxAbove))); _numMax.Increment = 15; scan.Controls.Add(_numMax);
            _lblMaxUnit = Note("MHz", new Point(1084, 34), 40, 20); _lblMaxUnit.AutoSize = true; scan.Controls.Add(_lblMaxUnit);
            BuildRange(scan);
            _numMax.ValueChanged += delegate
            {
                _maxAbove = (int)_numMax.Value; LabSettings.SaveMaxAboveStockMhz(_maxAbove);
                if (_scan == null || !_scan.Running) RefreshScanList();
                _chart.Invalidate();
            };
            _btnUseSame = Btn("Apply: same speed", new Point(586, 226), 150, Line); _btnUseSame.Visible = false;
            _btnUseBest = Btn("Apply: best efficiency", new Point(742, 226), 170, Line); _btnUseBest.Visible = false;
            _btnUseSame.Click += delegate { UseResult(Smart.SameSpeed(_plan, Usual.RefMhz, MarginMhz)); };
            _btnUseMax = Btn("Apply: max OC", new Point(908, 226), 130, Line); _btnUseMax.Visible = false;
            _btnUseBest.Click += delegate { UseResult(Smart.BestEfficiency(_plan, MarginMhz)); };
            _btnUseMax.Click += delegate { UseResult(Smart.MaxOc(_plan, MarginMhz)); };
            scan.Controls.Add(_btnUseSame); scan.Controls.Add(_btnUseBest); scan.Controls.Add(_btnUseMax);
            // The CURVE card's tick box, shown next to the result buttons instead when there are results (only one is ever visible; they stay in sync).
            _chkAuto2 = new CheckBox { Text = _chkAuto.Text, Checked = _chkAuto.Checked, AutoSize = true, ForeColor = Txt, BackColor = Color.Transparent, Visible = false };
            _chkAuto2.CheckedChanged += delegate { if (_chkAuto.Checked != _chkAuto2.Checked) _chkAuto.Checked = _chkAuto2.Checked; };
            _chkAuto.CheckedChanged += delegate { if (_chkAuto2.Checked != _chkAuto.Checked) _chkAuto2.Checked = _chkAuto.Checked; };
            scan.Controls.Add(_chkAuto2);
            _lblScan = Note(ScanIdleText, new Point(586, 66), 610, 50);
            scan.Controls.Add(_lblScan);
            // The status line holds two lines; a longer message is cut with "…", so the full text is also a tooltip.
            var scanTip = new ToolTip { AutoPopDelay = 30000 };
            _lblScan.TextChanged += delegate { scanTip.SetToolTip(_lblScan, _lblScan.Text); FitReco(); };
            _lblReco = Note("", new Point(586, 118), 610, 104); _lblReco.Font = UiScale.F("Segoe UI", 9.5f); _lblReco.ForeColor = Txt;
            scan.Controls.Add(_lblReco);
        }

        /// <summary>
        /// Stacks each card's contents from the real (scaled) text and control sizes, so nothing overlaps whatever DPI
        /// / text scaling Windows uses.
        /// </summary>
        private void Relayout()
        {
            int gap = Math.Max(6, _btnProfile.Height / 4);
            int pad = _lblProfNote.Left;

            // profile card: note → buttons + status → table (to the bottom)
            FitHeight(_lblProfNote, _cardProf, true);   // fixed text; the table needs the room for its five rows
            int y = _lblProfNote.Bottom + gap;
            _btnProfile.Top = y; _btnStopProfile.Top = y;
            _btnStopProfile.Left = _btnProfile.Right + gap;
            _lblProfile.Left = _btnStopProfile.Right + gap; _lblProfile.Width = Math.Max(40, _cardProf.ClientSize.Width - _lblProfile.Left - pad);
            FitProfileText();
            _lvPhases.Top = _btnProfile.Bottom + gap;
            _lvPhases.Height = Math.Max(_btnProfile.Height * 3, _cardProf.ClientSize.Height - _lvPhases.Top - pad);

            // curve card: text → flat-curve row → buttons
            FitHeight(_lblCurve, _cardCurve);
            y = _lblCurve.Bottom + gap;
            int x = pad;
            foreach (Control c in new Control[] { _lblFlat, _numMv, _lblMvArrow, _numMhz, _lblMhzUnit, _lblMargin, _numMargin, _lblMarginUnit })
            {
                if (c is Label) { c.AutoSize = true; }
                c.Left = x;
                c.Top = c is Label ? y + (_numMv.Height - c.Height) / 2 : y;
                x = c.Right + (c == _lblMhzUnit ? gap * 3 : gap / 2);
            }
            y = _numMv.Bottom + gap;
            x = pad;
            foreach (Control c in new Control[] { _btnApply, _btnReset, _btnManual, _btnRead }) { c.Top = y; c.Left = x; x = c.Right + gap; }
            // last row: power limit (when the card allows it), then the reapply tick box
            // memory row (button + what is applied), then the power limit, then the tick box; a group that doesn't fit
            // starts a new row
            y = _btnApply.Bottom + gap; x = pad;
            int right = _cardCurve.ClientSize.Width - pad, bottom = y;
            var groups = new List<Control[]> { new Control[] { _btnMem, _lblMem }, new Control[] { _btnGame } };
            if (_plDefaultMw > 0) groups.Add(new Control[] { _lblPl, _numPl, _lblPlUnit, _btnPl });
            // The reapply tick box moves next to the results once there are some (its twin, _chkAuto2); the point editor,
            // useful only on scan results, takes its place then. Same row count as before the editor existed.
            if (_autoInScan) groups.Add(_chkPoints.Checked ? new Control[] { _chkPoints, _btnPoints } : new Control[] { _chkPoints });
            else groups.Add(new Control[] { _chkAuto });
            groups.Add(new Control[] { _btnInfo });
            _chkPoints.Visible = _autoInScan; _btnPoints.Visible = _autoInScan && _chkPoints.Checked;
            foreach (Control[] grp in groups)
            {
                int wgrp = grp.Sum(c => c.Width) + gap / 2 * (grp.Length - 1);
                if (x > pad && x + wgrp > right) { x = pad; y = bottom + gap; }
                foreach (Control c in grp)
                {
                    c.Left = x; c.Top = y + (_btnMem.Height - c.Height) / 2;
                    x = c.Right + gap / 2;
                    bottom = Math.Max(bottom, Math.Max(c.Bottom, y + _btnMem.Height));
                }
                x += gap * 2;
            }
            _cardCurve.Height = Math.Max(_curveH0 > 0 ? _curveH0 : _cardCurve.Height, bottom + pad);   // shrinks back to the design height when a row goes away
            // A taller curve card (wrapped text, the power-limit row, large text scaling) pushes the scan card down and the
            // window grows with it, instead of the two cards overlapping (audit N-10).
            // Only once the window is scaled (_scanTop0 is taken in Load), and only for a real overlap.
            if (_scanTop0 > 0)
            {
                int scanTop = Math.Max(_scanTop0 - _topLoss, _cardCurve.Bottom + gap / 2);
                if (_cardScan.Top != scanTop)
                {
                    _cardScan.Top = scanTop;
                    if (_fitW0 == 0)
                    {
                        // Load, before the window follows its size: the window grows with the card, as designed. Also when
                        // the lab opens in Simple: until Load's ApplyView the window is still the Advanced layout, and
                        // CaptureFit measures it right after (a Simple start lost this push: bottom gap too small, audit).
                        int h = Math.Max(_clientH0, scanTop + _cardScan.Height + (_clientH0 - _scanTop0 - _cardScan.Height));
                        _designH = h;
                        ClientSize = new Size(ClientSize.Width, h);
                        _advClient = new Size(_advClient.Width, h);   // what Advanced comes back to after Simple (both views)
                    }
                    else if (scanTop + _topLoss != _scanTopNow)
                    {
                        // Later: the window grows (or shrinks back) by the same amount from the size the user gave it, and
                        // so do its designed and minimum height. Maximised, or while FitToWindow runs (it repeats its
                        // layout when the card moved), the scan card takes up the difference instead.
                        // (a move from FitToWindow giving up height above the card, _topLoss, is not a push)
                        int push = scanTop + _topLoss - _scanTopNow;
                        _scanTopNow = scanTop + _topLoss;
                        _fitH0 += push;
                        _advMin = new Size(_advMin.Width, _advMin.Height + push);
                        if (!_advanced) _advClient = new Size(_advClient.Width, _advClient.Height + push);   // Simple: on the way back
                        else if (!_fitting)
                        {
                            MinimumSize = new Size(MinimumSize.Width, Math.Min(MinimumSize.Height, _advMin.Height));
                            // (not past the screen's height: the scan card gives way instead) its Resize fits the cards
                            int room = UiScale.Area(this).Height - (Height - ClientSize.Height), h = Math.Min(ClientSize.Height + push, Math.Max(ClientSize.Height, room));
                            if (WindowState == FormWindowState.Normal && h != ClientSize.Height) ClientSize = new Size(ClientSize.Width, h);
                            else Ui(FitToWindow);   // guarded: the window may be closing (audit F-05)
                            MinimumSize = _advMin;
                            if (Bottom > UiScale.Area(this).Bottom) Top = Math.Max(UiScale.Area(this).Top, UiScale.Area(this).Bottom - Height);
                        }
                        else Ui(delegate { if (_advanced) MinimumSize = _advMin; });   // after FitToWindow: the minimum follows too (audit F-05)
                    }
                }
            }

            // scan card: buttons → description → recommendations → "Use" buttons at the bottom
            FitHeight(_lblScan, _cardScan);
            _btnStopScan.Left = _btnScan.Right + gap; _btnRestart.Left = _btnStopScan.Right + gap;
            // under the buttons: "Voltages [755] to [955] mV, every [25] mV"; next to them (free space there): "Ceiling: stock +
            // [300] MHz". A row of its own only if the card is too narrow for that.
            int row2 = _btnScan.Bottom + gap;
            Func<Control[], int, int, int> place = (cs, left, top) =>
            {
                foreach (Control c in cs) { c.Left = left; c.Top = c is Label ? top + (_numMax.Height - c.Height) / 2 : top; left = c.Right + gap / 2; }
                return left;
            };
            var ceil = new Control[] { _lblMax, _numMax, _lblMaxUnit };
            place(new Control[] { _lblFrom, _numFrom, _lblTo, _numTo, _lblEvery, _numStep, _lblStepUnit }, _btnScan.Left, row2);
            int below = _numFrom.Bottom;
            if (place(ceil, _btnRestart.Right + gap * 3, _btnRestart.Top + (_btnRestart.Height - _numMax.Height) / 2) > _cardScan.ClientSize.Width - pad)
            { place(ceil, _btnScan.Left, _numFrom.Bottom + gap / 2); below = _numMax.Bottom; }
            _lblScan.Top = below + gap;
            _btnUseSame.Top = _btnUseBest.Top = _btnUseMax.Top = _cardScan.ClientSize.Height - _btnUseSame.Height - pad;
            _btnUseBest.Left = _btnUseSame.Right + gap; _btnUseMax.Left = _btnUseBest.Right + gap;
            _chkAuto2.Left = _btnUseMax.Right + gap * 2; _chkAuto2.Top = _btnUseMax.Top + (_btnUseMax.Height - _chkAuto2.Height) / 2;
            FitAuto2();
            FitReco();
        }

        private int _scanTop0, _clientH0, _curveH0, _designH;   // scan card top and window height as designed, after DPI scaling

        // Advanced view at its designed size (after DPI scaling), for FitToWindow
        private int _fitW0, _fitH0, _chartW0, _chartH0, _profL0, _profH0, _curveTop0, _scanW0, _scanH0, _lvW0, _lvH0;
        private int _bottomGap0, _scanGap0, _viewL0, _updDx0, _updTop0, _scanMin, _topLossMax, _topLoss, _scanTopNow;
        private readonly List<Control> _tilePanels = new List<Control>();
        private int[] _tileL0, _tileW0;
        private bool _fitting;

        private void CaptureFit()
        {
            _fitW0 = UiScale.S(1240); _fitH0 = _designH;   // as designed: the real window may have been cut at the screen
            _chartW0 = _chart.Width; _chartH0 = _chart.Height;
            _profL0 = _cardProf.Left; _profH0 = _cardProf.Height; _curveTop0 = _cardCurve.Top;
            _scanW0 = _cardScan.Width; _scanH0 = _cardScan.Height; _lvW0 = _lvScan.Width; _lvH0 = _lvScan.Height;
            _bottomGap0 = _fitH0 - _cardScan.Bottom; _scanGap0 = _btnScan.Left - _lvScan.Right; _scanTopNow = _cardScan.Top;
            _updDx0 = _chart.Width - _updCard.Left; _updTop0 = _updCard.Top;
            foreach (Label v in _tile.Values) _tilePanels.Add(v.Parent);
            _tilePanels.Sort((p, q) => p.Left.CompareTo(q.Left));
            _tileL0 = _tilePanels.Select(p => p.Left).ToArray(); _tileW0 = _tilePanels.Select(p => p.Width).ToArray();
            _viewL0 = _viewButtons[0][0].Parent.Left;
            // Shorter than designed: card 1 (its table) and the chart beside it give up to 60 px, then the scan card down to
            // what its right-hand column needs (buttons, settings, description, three lines of recommendations, the
            // "Apply" row). Below that the window doesn't go: nothing overlaps.
            int pad = _lblProfNote.Left;
            int reco3 = TextRenderer.MeasureText("Ag\nAg\nAg", _lblReco.Font).Height;
            _scanMin = Math.Min(_scanH0, _lblReco.Top + reco3 + 6 + _btnUseSame.Height + pad);
            _topLossMax = Math.Min(S(60), Math.Max(0, _profH0 - (_lvPhases.Top + _btnProfile.Height * 3 + pad)));   // Relayout keeps the table >= 3 button heights
            int minClientH = _fitH0 - _topLossMax - (_scanH0 - _scanMin);
            // No narrower than designed either: the cards' rows are laid out for that width (small screens: Simple view).
            _advMin = new Size(_fitW0 + (Width - ClientSize.Width), minClientH + (Height - ClientSize.Height));
            if (_advanced) MinimumSize = _advMin;
        }

        /// <summary>
        /// Advanced view follows the window size: wider gives the extra width to the chart, the top tiles and the list of
        /// tested voltages (the cards on the right move along); taller gives the auto-tuner card and its list the extra
        /// height. Shorter than designed, the chart and card 1 give up some height, then the auto-tuner card.
        /// </summary>
        private void FitToWindow()
        {
            if (_fitW0 == 0 || !_advanced || _fitting || WindowState == FormWindowState.Minimized) return;
            _fitting = true;
            try
            {
                SuspendLayout();
                int dx = Math.Max(0, ClientSize.Width - _fitW0);
                _topLoss = Math.Min(_topLossMax, Math.Max(0, _fitH0 - ClientSize.Height));
                // top row: the tiles share the extra width, the view switch keeps its size at the right
                int tiles = _tileW0.Sum(), extra = dx, x = _tileL0[0];
                for (int i = 0; i < _tilePanels.Count; i++)
                {
                    int add = i == _tilePanels.Count - 1 ? extra : (int)((long)dx * _tileW0[i] / tiles);
                    extra -= add;
                    Control p = _tilePanels[i];
                    p.SetBounds(x, p.Top, _tileW0[i] + add, p.Height);
                    p.Controls[1].Width = p.Width - S(14);   // the value label
                    x = p.Right + (i + 1 < _tileL0.Length ? _tileL0[i + 1] - (_tileL0[i] + _tileW0[i]) : 0);
                }
                _viewButtons[0][0].Parent.Left = _viewL0 + dx;
                _chart.SetBounds(_chart.Left, _chart.Top, _chartW0 + dx, _chartH0 - _topLoss);
                _cardProf.SetBounds(_profL0 + dx, _cardProf.Top, _cardProf.Width, _profH0 - _topLoss);
                _cardCurve.Location = new Point(_profL0 + dx, _curveTop0 - _topLoss);
                // the update card keeps its place at the chart's right edge (also while it waits outside, in Simple)
                Point upd = new Point(_chart.Width - _updDx0, _updTop0 - _topLoss);
                if (_updCard.Parent == _chart) _updCard.Location = upd; else _updLoc = upd;
                _cardScan.Width = _scanW0 + dx;
                _lvScan.Width = _lvW0 + dx / 2;
                FitColumns(_lvScan);
                _btnScan.Left = _lblScan.Left = _lblReco.Left = _btnUseSame.Left = _lvScan.Right + _scanGap0;
                ResumeLayout(false);
                // The scan card takes the height left under the cards above it. Relayout places it first (under the
                // curve card), then the card's inside is laid out for its height.
                Relayout();
                int h = ClientSize.Height - _cardScan.Top - _bottomGap0;
                if (h < _scanMin && WindowState == FormWindowState.Normal)
                {
                    ClientSize = new Size(ClientSize.Width, ClientSize.Height + _scanMin - h);   // its Resize is ignored (_fitting)
                    h = _scanMin;
                }
                _cardScan.Height = Math.Max(_scanMin, h);
                _lvScan.Height = Math.Max(S(60), _lvH0 + _cardScan.Height - _scanH0);
                Relayout();   // the scan card's own rows: the "Apply" buttons go to its new bottom
                UpdateScanScroll();
                if (WindowState == FormWindowState.Normal) _advClient = ClientSize;   // back to this size after Simple
                _chart.Invalidate(); Invalidate(true);
            }
            finally { _fitting = false; }
        }

        private static Rectangle Inset(Rectangle r, int left) { return new Rectangle(r.X + UiScale.S(left), r.Y, r.Width - UiScale.S(left) - 1, r.Height); }

        /// <summary>Columns as wide as their longest text needs (fonts don't grow evenly with the scale, so fixed widths cut
        /// some at some scales), room to spare shared out evenly; the last column, the longest text, takes the rest.</summary>
        private static void FitColumns(ListView lv)
        {
            int n = lv.Columns.Count - 1, sum = 0, last = 0;
            var w = new int[n + 1];
            for (int i = 0; i <= n; i++)
            {
                w[i] = TextRenderer.MeasureText(lv.Columns[i].Text, HeaderFont).Width + UiScale.S(5) + 1;
                foreach (ListViewItem it in lv.Items)
                    if (i < it.SubItems.Count) w[i] = Math.Max(w[i], TextRenderer.MeasureText(it.SubItems[i].Text, lv.Font).Width + UiScale.S(6) + 1);
                if (i < n) sum += w[i]; else last = Math.Max(w[i], lv.ClientSize.Width / 3);
            }
            int spare = Math.Max(0, lv.ClientSize.Width - sum - last) / (n + 1);
            for (int i = 0; i < n; i++) if (lv.Columns[i].Width != w[i] + spare) lv.Columns[i].Width = w[i] + spare;
            // -2 fills the rest: no blank header strip. Only when it does not already: every write repaints the whole list.
            if (lv.Columns.Cast<ColumnHeader>().Sum(c => c.Width) != lv.ClientSize.Width) lv.Columns[n].Width = -2;
        }

        /// <summary>Writes only the cells that changed. Clearing and filling the list at every step made it flash and jump back to the top.</summary>
        private static void FillRows(ListView lv, List<ListViewItem> rows)
        {
            for (int i = 0; i < Math.Min(rows.Count, lv.Items.Count); i++)
            {
                ListViewItem now = lv.Items[i], it = rows[i];
                for (int c = 0; c < it.SubItems.Count; c++) if (now.SubItems[c].Text != it.SubItems[c].Text) now.SubItems[c].Text = it.SubItems[c].Text;
                if (now.ForeColor != it.ForeColor) now.ForeColor = it.ForeColor;
                if (now.ToolTipText != it.ToolTipText) now.ToolTipText = it.ToolTipText;
            }
            if (rows.Count == lv.Items.Count) return;
            lv.BeginUpdate();
            while (lv.Items.Count > rows.Count) lv.Items.RemoveAt(lv.Items.Count - 1);
            for (int i = lv.Items.Count; i < rows.Count; i++) lv.Items.Add(rows[i]);
            lv.EndUpdate();
        }

        /// <summary>No scroll bar while every row of the scan list (and the profile table) fits; one as soon as they
        /// don't (also after a resize).</summary>
        private void UpdateScanScroll()
        {
            foreach (ListView lv in new[] { _lvScan, _lvPhases })
            {
                if (lv.Items.Count == 0) { if (lv.Scrollable) lv.Scrollable = false; continue; }
                // Measured from the top visible row (= under the header): row 0's Top goes negative once the list is
                // scrolled down, which used to drop the scroll bar and leave the bottom rows unreachable (audit F-04).
                Rectangle first = lv.Items[0].Bounds;
                int top = lv.TopItem != null ? lv.TopItem.Bounds.Top : first.Top;
                bool need = top + first.Height * lv.Items.Count > lv.ClientSize.Height;
                if (need != lv.Scrollable) lv.Scrollable = need;
                FitColumns(lv);
            }
        }

        /// <summary>The tick box next to the result buttons stays inside the card: a wide active button ("✓ best
        /// efficiency (active)") at large text scaling leaves less room, so the label gets shorter (audit N-10).</summary>
        private void FitAuto2()
        {
            if (_chkAuto2 == null || _cardScan == null) return;
            int right = _cardScan.ClientSize.Width - _lblProfNote.Left;
            foreach (string t in new[] { _chkAuto.Text, "Reapply at startup", "Reapply" })
            {
                _chkAuto2.Text = t;
                if (_chkAuto2.Right <= right) break;
            }
        }

        /// <summary>The recommendations reach down to the "Use" buttons, or to the card's edge while those are hidden.</summary>
        private void FitReco()
        {
            if (_lblReco == null || _btnUseSame == null || _cardScan == null || _lblProfNote == null) return;
            bool buttons = _btnUseSame.Visible || _btnUseBest.Visible || _btnUseMax.Visible;
            int bottom = buttons ? _btnUseSame.Top - 6 : _cardScan.ClientSize.Height - 8;
            // No room for all of it: the fixed description above gives its place (a status there stays)
            int w = Math.Max(40, _cardScan.ClientSize.Width - _lblReco.Left - _lblProfNote.Left), under = _lblScan.Bottom + Math.Max(6, _btnProfile.Height / 4);
            bool drop = buttons && _lblScan.Text == ScanIdleText && _lblReco.Text.Length > 0 &&
                TextRenderer.MeasureText(_lblReco.Text, _lblReco.Font, new Size(w, int.MaxValue), TextFormatFlags.WordBreak).Height > bottom - under;
            _lblScan.Visible = !drop; _lblReco.Top = drop ? _lblScan.Top : under;
            int line = _lblReco.Font.Height;
            _lblReco.Height = Math.Max(line, (bottom - _lblReco.Top) / line * line) + 2;   // whole lines only
            // and across to the card's right margin: the card grows with the window, the text uses it (audit F-05)
            _lblReco.Width = w;
        }

        /// <summary>The profile's status next to its buttons: one or two lines, centred on them.</summary>
        private void FitProfileText()
        {
            int two = TextRenderer.MeasureText("Ag" + Environment.NewLine + "Ag", _lblProfile.Font).Height;
            int need = TextRenderer.MeasureText(_lblProfile.Text.Length > 0 ? _lblProfile.Text : "Ag", _lblProfile.Font, new Size(_lblProfile.Width, int.MaxValue), TextFormatFlags.WordBreak).Height;
            _lblProfile.Height = Math.Min(two, need) + 2;
            _lblProfile.Top = _btnProfile.Top + (_btnProfile.Height - _lblProfile.Height) / 2;
        }

        private static void FitHeight(Label l, Control card, bool oneLine = false)
        {
            l.Width = card.ClientSize.Width - l.Left - card.Controls[0].Left;   // right margin = the card title's left margin
            string t = string.IsNullOrEmpty(l.Text) ? "Ag" + Environment.NewLine + "Ag" : l.Text;
            Size need = TextRenderer.MeasureText(t, l.Font, new Size(l.Width, int.MaxValue), TextFormatFlags.WordBreak);
            l.Height = Math.Max(need.Height, oneLine ? 0 : TextRenderer.MeasureText("Ag" + Environment.NewLine + "Ag", l.Font).Height) + 2;
        }

        private Panel CardPanel(string title, Point at, Size size)
        {
            var p = new Panel { Location = at, Size = size, BackColor = Card };
            p.Controls.Add(new Label { Text = title, ForeColor = Dim, Font = TitleFont, Location = new Point(12, 8), AutoSize = true });
            Controls.Add(p); Round(p, 12); return p;
        }
        private Label Note(string t, Point at, int w, int h) { return new Label { Text = t, ForeColor = Dim, Location = at, Size = new Size(w, h), AutoEllipsis = true }; }
        private Button Btn(string t, Point at, int w, Color c)
        {
            // The text is measured in screen pixels but the width is in 96-dpi units (AutoScale scales it once more): convert,
            // or every text-sized button came out k times too wide at 125-175 % (audit F-09).
            w = Math.Max(w, (int)Math.Ceiling(TextRenderer.MeasureText(t, Font).Width / UiScale.K) + 26);
            var b = new FlatButton { Text = t, Location = at, Size = new Size(w, 30), FlatStyle = FlatStyle.Flat, BackColor = c, ForeColor = Color.White, UseVisualStyleBackColor = false, Cursor = Cursors.Hand };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = c == Accent ? AccentHover : Hover;
            b.FlatAppearance.MouseDownBackColor = c == Accent ? AccentHover : Hover;
            // Disabled, WinForms draws a flat button's text in a dark system grey (unreadable on these colours): grey
            // button, dim text instead
            b.Paint += delegate(object o, PaintEventArgs e)
            {
                if (b.Enabled) return;
                using (var br = new SolidBrush(Line)) e.Graphics.FillRectangle(br, b.ClientRectangle);
                TextRenderer.DrawText(e.Graphics, b.Text, b.Font, b.ClientRectangle, Dim,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            };
            Round(b, 8);
            return b;
        }
        private NumericUpDown Num(Point at, int min, int max, int v)
        {
            return new NumericUpDown { Location = at, Size = new Size(72, 24), Minimum = min, Maximum = max, Value = v, BackColor = Bg, ForeColor = Txt, BorderStyle = BorderStyle.FixedSingle, Increment = 5 };
        }
        private static readonly Color SelectedRow = Color.FromArgb(44, 62, 96);   // selected list row (List)
        private ListView List(Point at, Size s, string[] cols, int[] widths)
        {
            var lv = new ListView { Location = at, Size = s, View = View.Details, FullRowSelect = true, Scrollable = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, BackColor = Bg, ForeColor = Txt, BorderStyle = BorderStyle.None };
            for (int i = 0; i < cols.Length; i++) lv.Columns.Add(cols[i], widths[i]);
            // Dark header instead of the white system one, and every row drawn in the lab's own colours (the dark theme
            // paints selected / hovered rows navy with the row's dark system text: unreadable).
            lv.OwnerDraw = true;
            lv.DrawColumnHeader += delegate(object o, DrawListViewColumnHeaderEventArgs e)
            {
                using (var b = new SolidBrush(Line)) e.Graphics.FillRectangle(b, e.Bounds);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, HeaderFont, Inset(e.Bounds, 5), Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            };
            lv.DrawItem += delegate(object o, DrawListViewItemEventArgs e) { e.DrawDefault = false; };
            lv.HandleCreated += delegate { try { SetWindowTheme(lv.Handle, "DarkMode_Explorer", null); } catch { } };   // dark scroll bars (Windows 10 1809+)
            lv.DrawSubItem += delegate(object o, DrawListViewSubItemEventArgs e)
            {
                // Every row drawn here (audit F-08): the dark theme's hover row painted dark text on navy, and default rows
                // sat 4 px left of the selected one.
                using (var b = new SolidBrush(e.Item.Selected ? SelectedRow : lv.BackColor)) e.Graphics.FillRectangle(b, e.Bounds);
                bool own = !e.Item.UseItemStyleForSubItems;
                Color fc = own ? e.SubItem.ForeColor : e.Item.ForeColor;
                HorizontalAlignment al = e.Header != null ? e.Header.TextAlign : HorizontalAlignment.Left;
                TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
                    | (al == HorizontalAlignment.Right ? TextFormatFlags.Right : al == HorizontalAlignment.Center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left);
                Rectangle r = e.Bounds;
                if (e.ColumnIndex == 0) r.Width = lv.Columns[0].Width;   // column 0's bounds span the whole row
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, own ? e.SubItem.Font : e.Item.Font, Inset(r, 6), fc, f);
                // the column lines the dark theme drew through default rows (now every row is drawn here)
                if (e.ColumnIndex < lv.Columns.Count - 1) using (var pen = new Pen(GridLine)) e.Graphics.DrawLine(pen, r.Right - 1, r.Top, r.Right - 1, r.Bottom - 1);
            };
            return lv;
        }

        // ---------------- updates ----------------
        // A small card in the chart's lower-right corner (790-1240 mV, under ~1200 MHz): a V/F curve never goes there,
        // and the window has no spare row (it already fills a 1080p screen at 125 %).
        private Panel _updCard, _updStripe, _updTrack, _updBar;
        private Label _updTitle, _updText, _updClose;
        private Button _updGo, _updNotes;
        private UpdateInfo _upd;
        private volatile bool _updWorking;
        private Timer _updHide;

        private void BuildUpdateCard()
        {
            _updCard = new Panel { Location = new Point(316, 262), Size = new Size(362, 110), BackColor = Line, Visible = false };
            _updStripe = new Panel { Location = new Point(0, 0), Size = new Size(4, 110), BackColor = Accent };
            _updTitle = new Label { Location = new Point(18, 11), Size = new Size(300, 22), ForeColor = Txt, Font = UiScale.F("Segoe UI Semibold", 10.5f), AutoEllipsis = true };
            _updClose = new Label { Text = "✕", Location = new Point(334, 8), Size = new Size(20, 20), ForeColor = Dim, TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand };
            _updClose.MouseEnter += delegate { _updClose.ForeColor = Txt; };
            _updClose.MouseLeave += delegate { _updClose.ForeColor = Dim; };
            _updClose.Click += delegate { if (_outCard) HideOutside(); else if (!_updWorking) { _updOn = false; PlaceUpdCard(); } };
            _updText = new Label { Location = new Point(18, 35), Size = new Size(332, 34), ForeColor = Dim, AutoEllipsis = true };
            _updGo = Btn("Update and restart", new Point(18, 72), 150, Accent);
            _updGo.Click += delegate { if (_outCard) ApplyAgain(); else RunUpdate(); };
            _updNotes = Btn("What's new", new Point(_updGo.Right + 8, 72), 96, Card);
            _updNotes.Click += delegate { if (_outCard) ResetCurve(); else OpenUrl(_upd != null ? _upd.PageUrl : Updater.ReleasesPage); };
            // A disabled flat button keeps its colour and looks clickable: grey it out instead.
            foreach (Button b in new[] { _updGo, _updNotes })
            {
                Button bb = b; Color on = b.BackColor;
                bb.EnabledChanged += delegate { bb.BackColor = bb.Enabled ? on : Card; bb.ForeColor = bb.Enabled ? Color.White : Dim; };
            }
            // Download progress: a track where the buttons were (they are hidden meanwhile).
            _updTrack = new Panel { Location = new Point(18, 80), Size = new Size(326, 6), BackColor = Card, Visible = false };
            _updBar = new Panel { Location = new Point(0, 0), Size = new Size(0, 6), BackColor = Accent };
            _updTrack.Controls.Add(_updBar);
            _updCard.Controls.AddRange(new Control[] { _updStripe, _updTitle, _updClose, _updText, _updGo, _updNotes, _updTrack });
            // the buttons over the text label (scaled, its box reaches their rounded top and cut it flat); no keyboard
            // focus, or its white focus frame shows on "Update and restart" when the card opens in its own window
            foreach (Button b in new[] { _updGo, _updNotes }) b.BringToFront();   // reachable with Tab (FlatButton draws no focus frame) (audit F-18)
            Round(_updCard, 8);
            _chart.Controls.Add(_updCard);
        }

        private void StartUpdateCheck()
        {
            string[] args = Environment.GetCommandLineArgs();
            string from = Updater.UpdatedFrom(args);
            if (from != null) ShowUpdated(from);
            // Debug: show the "available" card for a made-up version (no download behind it: a click ends in "failed").
            if (Array.IndexOf(args, "--updatedemo") > 0) { OfferUpdate(new UpdateInfo { Version = new Version(9, 9, 9, 0), PageUrl = Updater.ReleasesPage }); return; }
            if (Array.IndexOf(args, "--noupdate") > 0) return;
            var t = new System.Threading.Thread(delegate()
            {
                UpdateInfo u = null;
                try { System.Threading.Thread.Sleep(3000); u = Updater.Check(); } catch { }   // offline / rate limited: say nothing
                if (u != null) Ui(delegate { OfferUpdate(u); });
            }) { IsBackground = true, Name = "UpdateCheck" };
            t.Start();
        }

        private volatile bool _closing;

        /// <summary>Runs m on the UI thread unless the window is closing or gone (audit N-05): checked when queued and
        /// again when it runs, since a close can come in between.</summary>
        private void Ui(MethodInvoker m)
        {
            if (_closing || IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate { if (!_closing && !IsDisposed && !Disposing) m(); }); }
            catch (InvalidOperationException) { }   // includes ObjectDisposedException: the window went away
        }

        private bool LabBusy { get { return _phaseIdx >= 0 || _game != null || (_scan != null && _scan.Running); } }
        /// <summary>An update restarts the lab: not during a profile or scan, the memory scan included (it was left out, so
        /// "Update and restart" cut a running memory scan off; audit FB-08).</summary>
        private bool UpdateMustWait { get { return LabBusy || MemScanRunning; } }

        private void ShowUpdCard(Color stripe, string title, string text)
        {
            if (_updHide != null) { _updHide.Stop(); _updHide.Dispose(); _updHide = null; }
            EndOutsideCard();
            _updStripe.BackColor = stripe; _updTitle.Text = title; _updText.Text = text; _updText.ForeColor = Dim;
            _updTrack.Visible = false; _updClose.Visible = true;
            _updOn = true; PlaceUpdCard();
        }

        private void OfferUpdate(UpdateInfo u)
        {
            _upd = u;
            ShowUpdCard(Accent, "Update available: " + Updater.Text(u.Version), "");
            _updGo.Text = "Update and restart"; _updGo.Visible = true; _updNotes.Visible = true; _updNotes.Left = _updGo.Right + Scale8();
            RefreshUpdateCard();
        }

        private int Scale8() { return Math.Max(8, _updGo.Height / 4); }

        /// <summary>Called every tick: no update while a profile or scan runs (the restart would cut it off).</summary>
        private void RefreshUpdateCard()
        {
            if (_upd == null || !_updOn || _updWorking || _updStripe.BackColor != Accent) return;
            bool busy = UpdateMustWait;
            _updGo.Enabled = !busy;
            string t = busy ? "Finish or stop the profile / scan first, then update."
                            : "You have " + Updater.Text(Updater.Current) + ". The lab updates and reopens by itself.";
            if (_updText.Text != t) _updText.Text = t;
        }

        private void ShowUpdated(string from)
        {
            ShowUpdCard(Good, "Updated to " + Updater.Text(Updater.Current), "Was " + from + ". Your profile, scan results and curve are kept.");
            _updGo.Visible = false; _updNotes.Visible = true; _updNotes.Left = _updGo.Left;
            _updHide = new Timer { Interval = 20000 };
            _updHide.Tick += delegate { if (_updHide != null) _updHide.Stop(); if (_updStripe.BackColor == Good) { _updOn = false; PlaceUpdCard(); } };
            _updHide.Start();
        }

        private void RunUpdate()
        {
            UpdateInfo u = _upd;
            if (u == null || _updWorking) return;
            if (UpdateMustWait) { UpdateFailed("finish or stop the profile / scan first"); return; }
            _updWorking = true;
            _updGo.Visible = false; _updNotes.Visible = false; _updClose.Visible = false;
            _updTitle.Text = "Updating to " + Updater.Text(u.Version);
            _updText.ForeColor = Dim; _updText.Text = "Downloading… 0 %";
            _updBar.Width = 0; _updTrack.Visible = true;
            int full = _updTrack.ClientSize.Width;
            var t = new System.Threading.Thread(delegate()
            {
                try
                {
                    string file = Updater.Download(u, pct =>
                    {
                        Ui(delegate { _updBar.Width = full * pct / 100; _updText.Text = "Downloading… " + pct + " %"; });
                    });
                    Ui(delegate { Install(file, u); });
                }
                catch (Exception ex) { string m = ex.Message; Ui(delegate { UpdateFailed(m); }); }
            }) { IsBackground = true, Name = "UpdateDownload" };
            t.Start();
        }

        private void Install(string file, UpdateInfo u)
        {
            if (_closing || IsDisposed) { try { File.Delete(file); } catch { } return; }   // the user closed the lab meanwhile: no swap, no relaunch
            if (UpdateMustWait) { try { File.Delete(file); } catch { } UpdateFailed("a profile or scan was started"); return; }
            _updBar.Width = _updTrack.ClientSize.Width;
            _updText.Text = "Checked. Restarting…";
            _updCard.Refresh();
            try { Updater.InstallAndRestart(file, Updater.Current); }
            catch (Exception ex) { try { File.Delete(file); } catch { } UpdateFailed(ex.Message); return; }
            Close();   // the new instance waits for this one to end
        }

        private void UpdateFailed(string why)
        {
            _updWorking = false;
            ShowUpdCard(Warn, "Update failed", "Nothing was changed: " + why.TrimEnd('.') + ".");
            _updText.ForeColor = Warn;
            _updGo.Text = "Try again"; _updGo.Visible = true; _updGo.Enabled = true; _updNotes.Visible = true; _updNotes.Enabled = true;
            _updNotes.Left = _updGo.Right + Scale8();
        }

        private static void OpenUrl(string url)
        {
            // Through Explorer: the lab runs elevated, and a browser started straight from it would be elevated too.
            try { System.Diagnostics.Process.Start(ExplorerExe, "\"" + url + "\""); } catch { }
        }

        /// <summary>Full path: a bare "explorer.exe" from an elevated process could pick up a copy in the working folder (audit F-20).</summary>
        private static string ExplorerExe { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"); } }

        // ---------------- live ----------------
        private void Tick()
        {
            if (_game != null) return;   // the load test has the GPU and shows the numbers itself
            Sample s = _nvml.Read();
            s.VoltageMv = NvCurve.VoltageMv();
            _last = s;
            _tile["Core"].Text = s.CoreMhz > 0 ? s.CoreMhz + " MHz" : "—";   // 0 = GPU asleep (laptop idle) or no valid reading
            _tile["Voltage"].Text = s.VoltageMv > 0 ? s.VoltageMv + " mV" : "—";
            _tile["Temp"].Text = s.TempC > 0 ? s.TempC + " °C" : "—";   // a failed read is no reading
            _tile["Temp"].ForeColor = s.TempC >= _pauseC ? Accent : s.TempC >= _pauseC - 10 ? Warn : Txt;
            int memC = NvCurve.MemoryTempC();   // the memory's own temperature, on cards that report one
            _lastMemC = memC;   // Simple view reuses it: one sensor read per tick (audit F-17)
            TileHead("Memory", memC > 0 ? "MEMORY · " + memC + " °C" : "MEMORY");
            _tileHead["Memory"].ForeColor = memC >= MemScan.MemPauseC ? Accent : memC >= MemScan.MemPauseC - 10 ? Warn : Dim;
            _tile["Power"].Text = s.PowerW.ToString("F0") + (s.PowerLimitW > 0 ? " / " + s.PowerLimitW.ToString("F0") : "") + " W";
            _tile["Load"].Text = s.LoadPct >= 0 ? s.LoadPct + " %" : "—";
            RefreshUpdateCard();
            _tile["Memory"].Text = s.MemMhz > 0 ? s.MemMhz + " MHz" : "—";
            _tile["Limited by"].Text = LimitText(s) + (s.PState >= 0 ? "  · P" + s.PState : "");

            if (s.LoadPct > 20) { _history.Add(s); if (_history.Count > 240) _history.RemoveAt(0); }
            if (_phaseIdx >= 0) ProfileTick(s);
            string prog = ScanProgressText(); if (prog != null) _lblScan.Text = prog;
            bool scanning = _scan != null && _scan.Running;
            if (scanning) _scan.ShowNote();
            else if (_phaseIdx >= 0 && _phaseIdx < _phases.Count && _load != null)
                _load.Note = new LoadNote { Now = s, Title = "PROFILE · " + _lblProfile.Text, Why = "Learns what your GPU runs at by itself. Nothing on the GPU is changed." };
            // While a scan runs its status line (what is being tested / warming up) is the thing to watch: white and bold.
            if (scanning != (_lblScan.ForeColor == Txt))
            {
                _lblScan.ForeColor = scanning ? Txt : Dim;
                if (_scanFont == null) _scanFont = new Font(Font, FontStyle.Bold);
                _lblScan.Font = scanning ? _scanFont : Font;
            }
            if (_scanWasRunning && !scanning) { NoteLive(); ReadCurve(); RefreshScanList(); _tray.Note("Scan ended", _lblScan.Text); }   // scan over: curve is stock again, buttons back
            _scanWasRunning = scanning;
            bool profiling = _phaseIdx >= 0;
            if (_profWasRunning && !profiling) _tray.Note("Profile ended", _lblProfile.Text);
            _profWasRunning = profiling;
            MemoryTick(); GameButtons();
            WatchOutside();
            WatchStock(s);
            _tray.SetText(MemScanRunning ? string.Format("Memory scan: {0} · {1:F0} GB/s · {2} °C", _memScan.Step == "BASE" ? "stock" : _memScan.StepMhz.ToString("+0") + " MHz", _memScan.LiveGbps, s.TempC)
                        : scanning && _scan.Current != null ? string.Format("Scan: {0} MHz @ {1} mV · {2} °C", _scan.CurrentMhz, _scan.Current.VoltageMv, s.TempC)
                        : profiling ? string.Format("Profiling · {0} · {1} °C", _tile["Core"].Text, s.TempC)
                        : string.Format("{0} · {1} · {2} °C · {3:F0} W", LabPaths.AppName, _tile["Core"].Text, s.TempC, s.PowerW));
            _chart.Invalidate();
            SimpleTick(s);
        }

        // ---------------- curve ----------------
        private int _lowBy;   // the driver's last answer was this many MHz too low (the GPU was resting); _curve is corrected
        private string LowReadText { get { return "At rest the driver shows this GPU's stock curve about " + _lowBy + " MHz too low. The lab uses what it runs under load."; } }

        private void ReadCurve()
        {
            _curve = StockRef.Read(out _lowBy);
            if (_curve == null || _curve.Count == 0) { _curve = null; _lblCurve.Text = "Could not read the curve: " + (NvCurve.LastError.Length > 0 ? NvCurve.LastError : "no editable points") + ". This GPU or driver may not expose it; nothing can be changed here."; return; }
            CurvePoint top = _curve.Last();
            NvCurve.CoreRange(out _rangeMin, out _rangeMax);
            SetRanges();
            int edited = _curve.Count(p => p.OffsetMhz != 0);
            CurvePoint knee = Smart.StockKnee(_curve);
            SavedCurve applied = AppliedLabCurve();
            _lblCurve.Text = string.Format("{0} points, {1}–{2} mV, top {3} MHz. {4}{5}", _curve.Count, _curve[0].VoltageMv, top.VoltageMv, top.FreqMhz,
                applied != null ? string.Format("Applied by the lab: {0} MHz @ {1} mV{2}{3}. ", applied.Mhz, applied.Mv, applied.Margin != Search.DefaultMarginMhz ? ", margin " + applied.Margin + " MHz" : "", applied.Lowered.Count > 0 ? ", " + applied.Lowered.Count + " point(s) lowered by hand" : "")
                : edited > 0 && AppliedManual() != null ? "Manual overclock: " + SettingText(AppliedManual()) + ". " : edited > 0 ? edited + " points edited (curve is not stock, not by the lab). " : "Stock curve. ",
                _lowBy > 0 ? LowReadText : knee != null ? "Knee ≈ " + knee.VoltageMv + " mV / " + knee.BaseMhz + " MHz: above it, extra MHz cost much more voltage." : "");
        }

        /// <summary>The scan ceiling in force: the user's setting, capped by what the driver accepts.</summary>
        private int Ceiling { get { return _rangeMax > 0 ? Math.Min(_maxAbove, _rangeMax) : _maxAbove; } }

        /// <summary>The input fields take what THIS curve allows: its own voltage span, and clocks up to its top + the driver's range.</summary>
        private void SetRanges()
        {
            int top = _curve.Max(p => p.BaseMhz);
            SetRange(_numMv, _curve[0].VoltageMv, _curve.Last().VoltageMv);
            SetRange(_numMhz, 1, top + (_rangeMax > 0 ? _rangeMax : 1000));
        }

        private static void SetRange(NumericUpDown n, int min, int max)
        {
            if (max < min) max = min;
            decimal v = Math.Max(min, Math.Min(max, n.Value));
            n.Minimum = decimal.MinValue; n.Maximum = decimal.MaxValue;   // so the order of the two assignments can't throw
            n.Value = v; n.Minimum = min; n.Maximum = max;
        }

        /// <summary>Shows the power limit box when this card's limit can be changed, with the card's own range in percent.</summary>
        private void InitPower()
        {
            int now, def, min, max;
            if (_blocked != null) return;
            if (!_nvml.PowerLimit(out now, out def, out min, out max))
            {
                // Debug: show the controls on a GPU whose limit is fixed, to check the layout. Set still refuses.
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--demopower") < 0) return;
                _nvml.PowerLimitRaw(out now, out def, out min, out max); now = def;
                if (def <= 0 || min <= 0) return;
            }
            int pMin = (int)Math.Ceiling(min * 100.0 / def), pMax = (int)Math.Floor(max * 100.0 / def);
            if (pMax <= pMin) return;
            _plDefaultMw = def; _plMinMw = min; _plMaxMw = max;
            SetRange(_numPl, pMin, pMax);
            _numPl.Value = Math.Max(pMin, Math.Min(pMax, (int)Math.Round(now * 100.0 / def)));
            foreach (Control c in new Control[] { _lblPl, _numPl, _lblPlUnit, _btnPl }) c.Visible = true;
        }

        private void SetPowerLimit()
        {
            if (Blocked() || _plDefaultMw <= 0) return;
            if (LabBusy) { _lblCurve.Text = "The power limit can't be changed while a profile, scan or load test is running."; return; }
            int pct = (int)_numPl.Value;
            int mw = Math.Max(_plMinMw, Math.Min(_plMaxMw, (int)Math.Round(_plDefaultMw * pct / 100.0)));
            if (pct > 100 && MessageBox.Show(this, string.Format("Raise the power limit to {0} % ({1} W instead of {2} W)?\n\nThe GPU may draw that much more power: more heat and fan noise, and the power supply and cooling must be up to it. The value is inside the range the card's maker allows ({3}-{4} W).\n\nThe profile and scan results depend on the power limit: profile again after changing it.",
                    pct, mw / 1000, _plDefaultMw / 1000, _plMinMw / 1000, _plMaxMw / 1000), "Power limit", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            string err;
            if (!_nvml.SetPowerLimit(mw, out err)) { MessageBox.Show(this, "Could not set the power limit: " + err + ".", "Power limit"); return; }
            PowerStore.SaveMw(pct == 100 ? 0 : mw);   // the default needs no restoring
            _lblCurve.Text = string.Format("Power limit set to {0} % ({1} W).{2}{3}", pct, mw / 1000,
                pct == 100 ? "" : _chkAuto.Checked ? " It comes back after a reboot or wake." : " It is gone after a reboot (tick Reapply to keep it).",
                _typicalMv > 0 ? " Profile again: the usual full-load point has moved." : "");
        }

        private bool Blocked()
        {
            // the memory window is open: it owns the GPU until it closes (bring it forward instead)
            if (_memForm != null && !_memForm.IsDisposed) { _memForm.Show(); _memForm.Activate(); return true; }
            if (_blocked == null) return false;
            MessageBox.Show(this, _blocked, LabPaths.AppName);
            return true;
        }

        /// <summary>Fills the flat-curve fields with what the GPU does anyway (usual voltage, stock clock there): Apply on these changes nothing risky.</summary>
        /// <summary>The lab curve in effect: saved by Apply and the live curve is edited. Null = stock, or edited by something else.</summary>
        private SavedCurve AppliedLabCurve()
        {
            SavedCurve c = SavedNow();
            return c.Mv > 0 && c.Mhz > 0 && OursOnGpu() ? c.WithFlat(c.Mv, c.Mhz, c.Margin, c.Lowered) : null;
        }

        /// <summary>The core is not stock, and it is what the lab wrote last.</summary>
        private bool OursOnGpu()
        {
            if (_curve == null || !_curve.Any(p => p.OffsetMhz != 0)) return false;
            LabMark mark = LabMark.Load();
            return mark == null || mark.SameCore(_curve.ToDictionary(p => p.Slot, p => p.OffsetMhz));
        }

        /// <summary>gpu-curve.txt. Never change what comes back: copy it.</summary>
        private SavedCurve SavedNow()
        {
            // Asked twice a second while a curve is applied: the file is read again only when it changed (audit FB-13).
            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(CurveStore.FilePath); } catch { stamp = DateTime.MinValue; }
            if (_appliedRead == null || stamp != _appliedStamp || stamp == DateTime.MinValue) { _appliedRead = CurveStore.Load(); _appliedStamp = stamp; }
            return _appliedRead;
        }
        private SavedCurve _appliedRead; private DateTime _appliedStamp;

        private void PrefillSafe()
        {
            if (_curve == null) return;
            SavedCurve applied = AppliedLabCurve();   // the boxes show what is in effect, not the usual full load
            if (applied != null)
            {
                _numMv.Value = Math.Max(_numMv.Minimum, Math.Min(_numMv.Maximum, applied.Mv));
                _numMhz.Value = Math.Max(_numMhz.Minimum, Math.Min(_numMhz.Maximum, applied.Mhz));
                return;
            }
            CurvePoint a = _typicalMv > 0 ? Smart.Anchor(_curve, _typicalMv) : _curve.Last();   // not profiled: the top of the stock curve
            if (a == null) return;
            int mhz = _typicalMhz > 0 ? Math.Min(_typicalMhz, a.BaseMhz) : a.BaseMhz;
            _numMv.Value = Math.Max(_numMv.Minimum, Math.Min(_numMv.Maximum, a.VoltageMv));
            _numMhz.Value = Math.Max(_numMhz.Minimum, Math.Min(_numMhz.Maximum, mhz));
        }

        private void ApplyFlat()
        {
            if (Blocked() || _curve == null) return;
            if (LabBusy) return;   // not during a scan, nor a profile (it measures the stock curve) (audit F-03)
            int mv = (int)_numMv.Value, mhz = (int)_numMhz.Value;
            CurvePoint at = Smart.Anchor(_curve, mv);
            if (at == null) { MessageBox.Show(this, "The curve has no point at or below " + mv + " mV.", "Apply curve"); return; }
            int over = mhz - at.BaseMhz;
            bool tested = Smart.IsTested(_plan, at.VoltageMv, mhz);
            SavedCurve saved = CurveStore.Load();
            SortedDictionary<int, int> lowered = KeptLowered(saved, at.VoltageMv);
            string under = string.Format("Under {0} mV: what the scan proved minus the {1} MHz margin, or stock.{2}", at.VoltageMv, _margin,
                lowered.Count > 0 ? " " + lowered.Count + " point(s) you lowered by hand stay lowered (Point editor → Edit… changes them)." : "");
            string risk = over <= 0 ? "That is at or under the stock clock for this voltage, so it only caps the GPU."
                : tested ? "TESTED: the auto-tuner ran this clock for 2 minutes at this voltage (or a lower one)."
                : "NOT TESTED by the auto-tuner. Too low a voltage for the clock can crash games or the driver (screen goes black for a few seconds).";
            if (MessageBox.Show(this, string.Format("Set the GPU to {0} MHz at {1} mV and never higher?\n\nStock at {1} mV is {2} MHz, so this is {3:+0;-0} MHz for the same voltage.\n{4}\n{5}\n\nReset to stock undoes it.",
                    mhz, at.VoltageMv, at.BaseMhz, over, risk, under) + (AppliedManual() != null ? "\n\nThis replaces your manual overclock (" + SettingText(AppliedManual()) + ")." : ""),
                "Apply curve", MessageBoxButtons.OKCancel, over > 0 && !tested ? MessageBoxIcon.Warning : MessageBoxIcon.Question) != DialogResult.OK) return;

            // Remembered for the startup / wake reapply with its margin and the points lowered by hand (ApplyCurve).
            ApplyCurve(saved.WithFlat(mv, mhz, _margin, lowered), this);
        }

        private void ResetCurve()
        {
            if (_blocked != null || LabBusy) return;
            if (_memForm != null && !_memForm.IsDisposed) { _memForm.Activate(); return; }
            if (!NvCurve.ResetToStock()) MessageBox.Show(this, "Could not reset: " + NvCurve.LastError, "Reset");
            else
            {
                string memErr = _memOk && _memNow != 0 && !NvCurve.SetMemOffset(0) ? NvCurve.LastError ?? "unknown error" : null;
                // Stock is now the user's choice: nothing to bring back at the next startup. The tick box is kept.
                // Saved as soon as the curve is stock: when only the memory reset failed, the file used to stay as it
                // was and the curve came back at the next startup or wake (audit FB-09).
                _guard.Stop();
                CurveStore.Save(new SavedCurve { Auto = _chkAuto.Checked });
                GuardSignal.Release();
                if (memErr != null) MessageBox.Show(this, "The curve is stock, but the memory clock could not be reset: " + memErr + "\n\nIt will not be set again at startup; a restart of the PC clears it.", "Reset");
                else if (Nvml.LockLeft) MessageBox.Show(this, "The curve is stock, but the GPU clock cap could not be removed. A restart of the PC clears it.", "Reset");
            }
            NoteLive();
            if (_outCard) HideOutside();
            ReadCurve(); ReadMemory();
            RefreshScanList();
        }

        // ---------------- profile ----------------

        private int _profMem;   // memory offset that was on before the profile: goes back when it ends (0 = nothing to put back)

        private static string ProfileQuestion(bool edited, int mem)
        {
            string m = mem.ToString("+0;-0") + " MHz";
            return edited && mem != 0 ? "The curve and the memory clock are not stock right now. The profile has to measure the stock GPU.\n\nReset the curve to stock and profile?\n\n" +
                    "The curve stays at stock afterwards: apply it again. Your memory setting (" + m + ") goes back when the profile ends."
                : edited ? "The curve is not stock right now. The profile has to measure the stock GPU.\n\nReset the curve to stock and profile?\n\nIt stays at stock afterwards: apply it again."
                : "The memory clock is not stock right now (" + m + "). The profile has to measure the stock GPU.\n\nRun the memory at stock during the profile? Your setting goes back when it ends.";
        }

        /// <summary>Curve and memory clock to stock for the profile. Unlike "Reset to stock" the saved memory setting stays: the
        /// profile used to erase it without a word, and it never came back after a reboot either. With a stock curve the saved
        /// curve stays too (after a scan it is only waiting for the next startup). False = not at stock, don't profile.</summary>
        private bool StockForProfile(bool edited, int mem)
        {
            string problem = null;
            if (edited && !NvCurve.ResetToStock()) problem = "The curve could not be reset: " + NvCurve.LastError + ".";
            else
            {
                if (mem != 0 && !NvCurve.SetMemOffset(0)) problem = (edited ? "The curve is stock now (apply it again), but the" : "The") + " memory clock could not be set to stock: " + NvCurve.LastError + ".";
                _guard.Stop();
                if (edited) CurveStore.Save(new SavedCurve { Auto = _chkAuto.Checked, MemMhz = CurveStore.Load().MemMhz });
                else CurveStore.ClearPending();
                GuardSignal.Release();
            }
            NoteLive();
            ReadCurve(); ReadMemory();
            RefreshScanList();
            if (problem == null && (_curve == null || _curve.Any(p => p.OffsetMhz != 0))) problem = "The curve could not be read back as stock: " + NvCurve.LastError;
            if (problem != null) { MessageBox.Show(this, problem + "\n\nThe profile was not started.", "Profile"); return false; }
            if (Nvml.LockLeft) MessageBox.Show(this, "The curve is stock, but the GPU clock cap could not be removed. A restart of the PC clears it.", "Reset");
            return true;
        }

        /// <summary>The profile ended, was stopped, or the app closes: the memory offset goes back, with the same crash guard as
        /// Apply. Runs once per profile.</summary>
        private void RestoreAfterProfile()
        {
            int mem = _profMem; _profMem = 0;
            if (mem == 0) return;
            GuardSignal.Hold();
            SavedCurve c = CurveStore.Load(); c.Pending = true;
            string problem = !CurveStore.Save(c) ? "gpu-curve.txt could not be written (the crash guard needs it)" : NvCurve.SetMemOffset(mem) ? null : NvCurve.LastError;
            NoteLive();
            if (_closing) { CurveStore.ClearPending(); GuardSignal.Release(); return; }   // a clean close is not a crash
            _guard.Stop(); _guard.Start();
            ReadMemory();
            if (problem != null) Ui(delegate { MessageBox.Show(this, "The memory clock could not be put back to " + mem.ToString("+0;-0") + " MHz after the profile: " + problem + ".\n\nApply it again in the Memory overclock window.", "Profile"); });
        }

        private void StartProfile()
        {
            if (LabBusy || Blocked()) return;
            if (_curve == null) { MessageBox.Show(this, "The curve of this GPU could not be read (" + NvCurve.LastError + "), so there is nothing to tune.", "Profile"); return; }
            if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline)
            {
                MessageBox.Show(this, "The PC is on battery: the GPU is held far below its normal speed, so the profile would be wrong. Plug it in first.", "Profile");
                return;
            }
            ReadCurve(); ReadMemory();
            bool edited = _curve != null && _curve.Any(p => p.OffsetMhz != 0);
            int mem = _memOk ? _memNow : 0;
            if (edited || mem != 0)
            {
                if (MessageBox.Show(this, ProfileQuestion(edited, mem) + OtherTuners.Hint(), "Profile", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                if (!StockForProfile(edited, mem)) return;
            }
            _profMem = mem;
            _phases = Profile.Plan(); _phaseIdx = -1; _loaded = null; _heavySkipped = null;
            KeepAwake.On();
            _btnProfile.Enabled = false; _btnStopProfile.Enabled = true; _btnPoints.Enabled = false; _btnApply.Enabled = false; _btnReset.Enabled = false; _lvPhases.Items.Clear();
            NextPhase();
        }

        private void NextPhase()
        {
            if (_phaseIdx >= 0)
            {
                Phase was = _phases[_phaseIdx];
                Profile.Summarize(was); ShowPhases();
                // Still under full load, at stock: what the stock curve really is (it can read lower at rest).
                if (was.Name == Profile.Full && was.Samples.Count > 0 && _load != null && !_load.Closed) _loaded = NvCurve.Read();
            }
            _phaseIdx++;
            if (_phaseIdx >= _phases.Count) { FinishProfile(); return; }
            Phase p = _phases[_phaseIdx];
            _phaseStart = Mono.Now;   // not the wall clock: a time sync or DST step ended the phase early or stretched it (audit FB-10)
            if (p.Intensity <= 0) { if (_load != null) { _load.Close(); _load = null; } }
            else if (p.Name == Profile.Heavy) StartHeavy();
            else
            {
                if (_load == null || _load.Closed)
                {
                    _load = new GlLoad("GPU load · close this window to stop");
                    if (_load.Error != null) { StopProfile("3D load failed: " + _load.Error); return; }
                    if (!_load.OnNvidia) { string r = _load.Renderer; StopProfile("Stopped: the load ran on \"" + r + "\", not the NVIDIA GPU. Desktop: monitor on the NVIDIA card. Laptop: discrete GPU mode."); return; }
                }
                _load.Intensity = p.Intensity;
            }
        }

        // ----- heavy phase: the scan's test load on the stock curve, held at its lightest share (LoadFill 0: the CUDA check) -----
        // That gives the fastest clock the scan could prove at stock. Not left to LoadFill.Tick: with no clock to reach it climbs
        // while the GPU still sits at its low start-up clock and then stays at a share that pins it far lower (2115, not 2535 MHz).
        private CudaLoad _heavyCuda;
        private volatile int _heavyRun;     // which start is the current one: a start that finishes after Stop closes its own loads
        private string _heavySkipped;       // why the phase gave no reading (null = it did): the profile is saved without it
        private List<CurvePoint> _loaded;   // the stock curve as read at the end of the full phase

        /// <summary>Opens the loads on a thread of their own: the CUDA start takes seconds. The phase's time starts when they run.</summary>
        private void StartHeavy()
        {
            if (_load != null) { _load.Close(); _load = null; }
            int run = ++_heavyRun;
            new System.Threading.Thread(delegate()
            {
                string err = null; GlLoad g = null; CudaLoad c = null;
                try
                {
                    c = new CudaLoad();
                    if (!c.Open() || !c.Prepare()) err = c.Error ?? c.LastCudaError ?? "the CUDA load would not start";
                    else if (run == _heavyRun && !_closing)
                    {
                        g = new GlLoad("GPU load · close this window to stop", true);
                        if (g.Error != null || g.Closed) err = g.Error ?? "the 3D load would not start";
                        else if (!g.OnNvidia) err = "the 3D load ran on \"" + g.Renderer + "\"";
                    }
                }
                catch (Exception ex) { err = ex.Message; }
                Action drop = delegate { if (g != null) g.Close(); if (c != null) c.Dispose(); };
                if (run != _heavyRun || _closing) { drop(); return; }
                if (err != null) drop();
                Ui(delegate
                {
                    if (run != _heavyRun) { if (err == null) drop(); return; }
                    if (err != null) { SkipHeavy(err); return; }
                    var share = new LoadFill();
                    _load = g; _heavyCuda = c;
                    c.Duty = share.CheckDuty; g.Intensity = share.Film;
                    c.Start();
                    _phaseStart = Mono.Now;
                });
            }) { IsBackground = true, Name = "HeavyLoad" }.Start();
        }

        private void CloseHeavy()
        {
            _heavyRun++;
            CudaLoad c = _heavyCuda; _heavyCuda = null;
            if (c != null) c.Dispose();
        }

        /// <summary>No heavy reading: the profile is complete without it, results are then compared with the full phase as before.</summary>
        private void SkipHeavy(string why)
        {
            _heavySkipped = why;
            _phases.RemoveAll(p => p.Name == Profile.Heavy);
            FinishProfile();
        }

        /// <summary>One look at the heavy phase. True = nothing more to do this tick.</summary>
        private bool HeavyTick(Phase p, Sample s)
        {
            if (_heavyCuda == null) { _lblProfile.Text = "Starting the scan's heavy load…"; return true; }
            if (_heavyCuda.LastCudaError != null) { SkipHeavy(_heavyCuda.LastCudaError); return true; }
            if (_load.Error != null) { SkipHeavy(_load.Error); return true; }
            if (s.TempC >= _pauseC)   // the scan pauses here too: what has settled until now counts, or nothing
            {
                if ((Mono.Now - _phaseStart).TotalSeconds >= p.SettleSeconds + 15) NextPhase(); else SkipHeavy("the GPU got too hot (" + s.TempC + " °C)");
                return true;
            }
            return false;
        }

        private UsualLoad Usual { get { return new UsualLoad { Mv = _typicalMv, Mhz = _typicalMhz, HeavyMv = _heavyMv, HeavyMhz = _heavyMhz, FullProven = Smart.SameSpeed(_plan, _typicalMhz, MarginMhz) != null }; } }

        private string UsualText()
        {
            return string.Format("Usual full load: {0} MHz @ {1} mV.", _typicalMhz, _typicalMv) + (Usual.HeavySlower ? string.Format(" Heavy load: {0} MHz @ {1} mV.", _heavyMhz, _heavyMv) : "");
        }

        /// <summary>What the comparison with stock leaves out, one line for both views. Empty = nothing to add.</summary>
        private string CompareNote(Smart.Pick max)
        {
            UsualLoad u = Usual;
            if (u.HeavyCounts) return string.Format(" Compared with stock under the scan's heavy load ({0} MHz). Light games reach {1} MHz at stock; an applied result keeps them at its own clock.", u.HeavyMhz, u.Mhz);
            return u.HeavyMhz <= 0 && max != null && max.Mhz < u.Mhz ? " Slower than your usual clock? The profile may have used a lighter load than the scan: profile again, it now measures both." : "";
        }

        private void ProfileTick(Sample s)
        {
            Phase p = _phases[_phaseIdx];
            if (p.Name == Profile.Heavy && HeavyTick(p, s)) return;
            int left = p.Seconds - (int)(Mono.Now - _phaseStart).TotalSeconds;
            int total = _phases.Skip(_phaseIdx + 1).Sum(x => x.Seconds) + Math.Max(0, left);
            s.Phase = p.Name; p.Samples.Add(s);
            _lblProfile.Text = string.Format("{0} load · {1}:{2:00} left", p.Name, total / 60, total % 60);
            if (_load != null && _load.Error != null) { StopProfile("3D load failed: " + _load.Error); return; }
            if (_load != null && _load.Closed) { StopProfile("Stopped (load window closed)."); return; }
            if (left <= 0) NextPhase();
        }

        private void StopProfile(string why)
        {
            int idx = _phaseIdx; _phaseIdx = -1;
            KeepAwake.Off();
            if (_load != null) { var l = _load; _load = null; l.Close(); }
            CloseHeavy();
            bool scanning = _scan != null && _scan.Running;
            _btnProfile.Enabled = !scanning; _btnStopProfile.Enabled = false; _btnPoints.Enabled = !scanning;   // the editor waits for the profile
            _btnApply.Enabled = _btnReset.Enabled = !scanning;
            _lblProfile.Text = why;
            if (idx >= 0 && _phases != null && idx < _phases.Count) { Profile.Summarize(_phases[idx]); ShowPhases(); }
            RestoreAfterProfile();
        }

        private void FinishProfile()
        {
            Phase full = _phases.First(p => p.Name == Profile.Full), heavy = _phases.FirstOrDefault(p => p.Name == Profile.Heavy);
            if (_loaded != null && _loaded.All(p => p.OffsetMhz == 0)) StockRef.Save(_loaded);
            _typicalMv = full.MedMv; _typicalMhz = full.MedMhz;
            if (heavy != null)
            {
                CurvePoint h = heavy.MedMv > 0 && _curve != null ? Smart.Anchor(_curve, heavy.MedMv) : null;
                string bad = heavy.MedMv <= 0 || heavy.MedMhz <= 0 ? "no clock or voltage reading" : Profile.FullLoadProblem(heavy, h != null ? h.BaseMhz : 0);
                if (bad != null) { _heavySkipped = bad; _phases.Remove(heavy); heavy = null; }
            }
            _heavyMv = heavy != null ? heavy.MedMv : 0; _heavyMhz = heavy != null ? heavy.MedMhz : 0;
            string tuners = OtherTuners.Running();
            StopProfile(string.Format("{0}{1}{2}", UsualText(), _heavySkipped != null ? " No heavy-load reading: " + _heavySkipped + "." : "", tuners.Length > 0 ? " " + tuners + " is running: if it changes clocks, set it to stock and profile again." : ""));
            if (_typicalMv <= 0 || _typicalMhz <= 0) { _lblProfile.Text = "Profile failed: the GPU voltage or clock could not be read."; return; }
            CurvePoint at = Smart.Anchor(_curve, _typicalMv);   // the profile runs on the stock curve (StartProfile)
            string problem = Profile.FullLoadProblem(full, at != null ? at.BaseMhz : 0);
            if (problem != null)
            {
                // Not saved: the scan would plan around a clock the GPU only showed because it was half idle.
                // The table keeps showing this run (with its Busy %); the scan keeps the last saved profile, if any.
                int oldMv = _typicalMv, oldMhz = _typicalMhz; UsualLoad saved = new UsualLoad();
                try { saved = UsualLoad.Parse(LabPaths.ReadLinesShared(ProfilePath)); } catch { }
                TakeUsual(saved);
                string msg = string.Format("Profile not saved: {0} ({1} MHz @ {2} mV, {3:F0} W), so that is not its real full-load clock.", problem, oldMhz, oldMv, full.MedW);
                _lblProfile.Text = msg;
                MessageBox.Show(this, msg + "\n\nOn a laptop: switch to discrete GPU / dGPU-only mode (MUX, in the maker's app or BIOS), plug in the charger, and close games, video and other GPU apps. Check that no frame-rate cap is set in the NVIDIA app or Control Panel. Then profile again.\n\nIf it still happens, please add the GPU info report to a GitHub issue.", "Profile");
                return;
            }
            if (!SaveProfile()) { TakeUsual(new UsualLoad()); return; }
            ReadCurve(); PrefillSafe();
            RebuildPlan(); RefreshScanList();
            // "--profile --autoscan" (started on purpose with those words): carry on with the scan, no question asked.
            string[] args = Environment.GetCommandLineArgs();
            if (!_autoScanned && Array.IndexOf(args, "--profile") > 0 && Array.IndexOf(args, "--autoscan") > 0) { _autoScanned = true; StartScan(false); }
        }

        private void TakeUsual(UsualLoad u) { _typicalMv = u.Mv; _typicalMhz = u.Mhz; _heavyMv = u.HeavyMv; _heavyMhz = u.HeavyMhz; }

        private bool _autoScanned;

        private void ShowPhases()
        {
            _lvPhases.Items.Clear();
            foreach (Phase p in _phases.Where(x => x.Samples.Count > 0))
                _lvPhases.Items.Add(new ListViewItem(new[] { p.Name, p.MedLoadPct >= 0 ? p.MedLoadPct + "%" : "—", p.MedMhz.ToString(), p.MedMv > 0 ? p.MedMv.ToString() : "—", p.MedW.ToString("F0"), p.MedTempC + " (" + p.MaxTempC + ")", p.MainLimit }));
            UpdateScanScroll();   // the last phase was hidden without a scroll bar when the table was too short
        }

        private string ProfilePath { get { return Path.Combine(_dir, "profile.txt"); } }

        private bool SaveProfile()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("typical " + _typicalMv + " " + _typicalMhz + " " + DateTime.Now.ToString("s", CultureInfo.InvariantCulture));
            foreach (Phase p in _phases)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "phase {0} {1} {2} {3:F1} {4} {5} {6} {7}", p.Name, p.MedMhz, p.MedMv, p.MedW, p.MedTempC, p.MaxTempC, p.MainLimit.Replace(' ', '_'), p.MedLoadPct));
            // The scan results are filed under the voltages planned from the OLD usual voltage: a new profile that lands
            // 5 mV off shows none of them. Nothing is deleted, and with the old numbers kept here they can be brought back.
            try { if (File.Exists(ProfilePath)) File.Copy(ProfilePath, Path.Combine(_dir, "profile.prev.txt"), true); } catch { }
            try { LabPaths.WriteAtomic(ProfilePath, sb.ToString()); return true; }   // never half-written (audit N-11)
            catch (Exception ex) { _lblProfile.Text = "The profile could not be saved: " + ex.Message; return false; }
        }

        private void LoadProfile()
        {
            // Read shared and never throw: this runs in Shown, before the live timer starts (audit N-11).
            string[] lines;
            try { lines = LabPaths.ReadLinesShared(ProfilePath); }
            catch (Exception ex) { _lblProfile.Text = "The saved profile could not be read: " + ex.Message; return; }
            if (lines == null) { _lblProfile.Text = "Not profiled yet."; return; }
            _phases = new List<Phase>();
            TakeUsual(UsualLoad.Parse(lines));
            foreach (string l in lines)
            {
                string[] f = l.Split(' ');
                if (f[0] == "phase" && f.Length >= 8)
                {
                    var p = new Phase { Name = f[1], MainLimit = f[7].Replace('_', ' ') };
                    Inv.TryInt(f[2], out p.MedMhz); Inv.TryInt(f[3], out p.MedMv);
                    double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out p.MedW);
                    Inv.TryInt(f[5], out p.MedTempC); Inv.TryInt(f[6], out p.MaxTempC);
                    if (f.Length >= 9) Inv.TryInt(f[8], out p.MedLoadPct);
                    p.Samples.Add(new Sample()); _phases.Add(p);
                }
            }
            ShowPhases();
            _lblProfile.Text = UsualText();
        }

        // ---------------- scanner (UI + plan only) ----------------
        /// <summary>Rebuilds the plan from the curve + journal. Returns the crash message if the last run died mid-step.</summary>
        /// <summary>What the picks' curves and stock really ran at (GameClocks.Key).</summary>
        private Dictionary<string, GameClocks> _games = new Dictionary<string, GameClocks>();
        /// <summary>null = the stock curve; result null = not measured.</summary>
        private GameClocks Game(Smart.Pick p) { GameClocks g; return _games.TryGetValue(GameClocks.Key(p, MarginMhz, _typicalMhz), out g) ? g : null; }

        /// <summary>The scan is finished, only the picks' game clocks are missing (results of 0.3.13.3 and older, another margin).</summary>
        private bool GamesDue()
        {
            if (_typicalMhz <= 0 || !_plan.Any(p => p.Scheduled) || _plan.Any(p => p.Todo || p.ColdDue || Smart.ProofGone(_plan, p))) return false;
            return GameClocks.Missing(Smart.Picks(_plan, Usual, MarginMhz), _games, MarginMhz, _typicalMhz).Count > 0;
        }

        private string RebuildPlan()
        {
            if (_scan != null && _scan.Running) return null;
            ShowRange();
            Phase idle = _phases == null ? null : _phases.FirstOrDefault(q => q.Name == "Idle");
            Search.IdleMv = idle != null ? idle.MedMv : 0;
            var full = Smart.PlanScan(Smart.Lift(_curve, null, _typicalMv, _typicalMhz), _typicalMv, _range);
            // A step still open in the journal is a crash only if nobody is scanning right now (a second lab window
            // shares the journal).
            string crash = _journal.Replay(full, !ScanLock.HeldElsewhere());
            _plan = Smart.Visible(full); _games = _journal.Games();
            if (crash != null) _lblScan.Text = crash;
            return crash;
        }

        /// <summary>After a crash mid-scan the curve may still hold the clock that crashed: never leave that for gaming.</summary>
        private void RecoverFromCrash(string crash)
        {
            if (crash == null || _dry || _curve == null || !_curve.Any(p => p.OffsetMhz != 0)) return;
            if (NvCurve.ResetToStock()) { NoteLive(); ReadCurve(); _lblScan.Text = crash + " The curve was still changed, so it was put back to stock."; }
        }

        // ---------------- scanner ----------------
        /// <summary>The "Limited by" tile. During a scan "none" looked like a fault: the clock under test is what holds the GPU there.</summary>
        private string LimitText(Sample s)
        {
            string t = Nvml.ReasonText(s.Reasons & ~0x400UL);
            return t != "none" ? t : _scan != null && _scan.Running ? "test clock" : "nothing";
        }

        private void StartScan(bool ask)
        {
            if (_scan != null && _scan.Running) return;
            if (_phaseIdx >= 0) return;
            if (Blocked()) return;
            if (ScanLock.HeldElsewhere()) { _lblScan.Text = "Another GPU curve lab window is already scanning."; return; }
            if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline)
            {
                MessageBox.Show(this, "The PC is on battery: the GPU is held far below its normal speed, so the scan would find nothing useful. Plug it in first.", "Auto-tuner");
                return;
            }
            if (_typicalMv <= 0 || _curve == null)
            {
                MessageBox.Show(this, "Profile the GPU first (step 1). The scan is planned around the voltage and clock your GPU really runs at under full load, and that has to be measured, not guessed.", "Auto-tuner");
                return;
            }
            RecoverFromCrash(RebuildPlan());   // pick up anything the other lab window wrote meanwhile
            if (!_plan.Any(p => p.Scheduled)) { _lblScan.Text = "The curve has no points in the range the profile found, so there is nothing to scan. Profile again."; return; }
            Smart.Reopen(_plan, Ceiling);
            int left = _plan.Count(p => p.Todo || Smart.ProofGone(_plan, p)), cold = _plan.Count(p => p.ColdDue);
            bool games = left == 0 && cold == 0 && GamesDue();
            if (left == 0 && cold == 0 && !games) { _lblScan.Text = "Every voltage in the range is already tested and cold-checked. Change the range, or Start over to scan again."; RefreshScanList(); return; }
            if (games && ask && !_dry && MessageBox.Show(this, "Measure what each of the three settings really runs at in light and heavy games?\n\nTakes about 2 minutes with the GPU at full load: each curve is applied and tested shortly, stock too. " +
                "The curve and the memory clock are stock when it ends: apply yours again afterwards.", "Auto-tuner", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            if (left == 0 && cold > 0 && ask && !_dry && MessageBox.Show(this, string.Format("Cold-check the {0} voltages found so far? Takes about {1}–{2} minutes: the GPU cools down, then each found clock runs briefly on the cool GPU, where it really reaches that clock.\n\n" +
                "A clock that fails is searched again lower (a short black screen is possible). The curve and the memory clock are stock when it ends.", cold, cold * 2, cold * 3), "Auto-tuner", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            if (left > 0 && ask && !_dry && MessageBox.Show(this, string.Format("Scan {0} voltages? It takes roughly {1}–{2} minutes with the GPU at full load and the fans loud, plus a short cold check of each result at the end.\n\n" +
                "Games or the driver may crash during it (black screen for a few seconds, rarely a freeze). That's how it finds the limit. Progress is saved, so just open this app again and press Continue.\n\n" +
                "Close games and other GPU apps first, and leave the PC alone meanwhile. Any curve or memory overclock you applied is removed: both are stock when the scan ends (Apply them again, or they come back at the next startup / wake if reapply is on).{3}", left, left * MinutesLow, left * MinutesHigh,
                _maxAbove > Search.DefaultMaxAboveStockMhz ? string.Format("\n\nYou set the scan to try up to stock +{0} MHz{1}. Far above stock a failed step is more likely to freeze the whole PC (hard reset needed) than to give a short black screen. The scan climbs in the smallest steps up there, but the risk is yours.", _maxAbove, Ceiling < _maxAbove ? " (the driver allows +" + Ceiling + ")" : "") : "") + OtherTuners.Hint(),
                "Auto-tuner", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            Phase idle = _phases == null ? null : _phases.FirstOrDefault(q => q.Name == "Idle");
            _scan = new ScanEngine(_journal, _plan) { DryRun = _dry, MaxAboveStockMhz = _maxAbove, TypicalMv = _typicalMv, TypicalMhz = _typicalMhz, RangeText = RangeText(),
                CoarseMhz = _tune.CoarseMhz, MaxBelowMhz = _tune.MaxBelowMhz, StepSeconds = _tune.StepSeconds, ConfirmSeconds = _tune.ConfirmSeconds, IdleTempC = idle != null ? idle.MedTempC : 0, Usual = Usual, MarginMhz = MarginMhz };
            if (_dry) { _scan.StepSeconds = 4; _scan.ConfirmSeconds = 6; }
            _scan.Status += msg => Ui(delegate { _lblScan.Text = msg; });
            _scan.Changed += () => Ui(delegate { RefreshScanList(); });
            _scan.Measured += g => Ui(delegate { _games = g; RefreshScanList(); });
            _btnScan.Enabled = false; _btnRestart.Enabled = false; _btnStopScan.Enabled = true; _btnProfile.Enabled = false; _btnApply.Enabled = false; _btnReset.Enabled = false; _btnPoints.Enabled = false; _numMax.Enabled = false; _numFrom.Enabled = _numTo.Enabled = _numStep.Enabled = false;
            _scanWasRunning = true;
            // The scan takes the curve and the memory offset off first: a freeze in its first minute is its own (journal), not
            // theirs. Started right after a profile, that minute is inside the guard of the memory offset it just put back.
            if (!_dry && _guard.Enabled) { _guard.Stop(); CurveStore.ClearPending(); GuardSignal.Release(); }
            _scan.Start();
        }

        private void RestartScan()
        {
            if (_scan != null && _scan.Running) return;
            if (_phaseIdx >= 0) return;   // not during a profile either (audit F-06)
            if (ScanLock.HeldElsewhere()) return;
            if (Blocked()) return;
            if (!_journal.HasEntries) return;
            if (MessageBox.Show(this, "Forget all scan results and start from scratch?", "Auto-tuner", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            _journal.Write("RESET", 0, 0, "start over");
            RebuildPlan(); RefreshScanList();
        }

        private void UseResult(Smart.Pick p)
        {
            if (p == null) return;
            // The pick already sits one clock bin under what the 2-minute run proved at this real voltage.
            _numMv.Value = Math.Max(_numMv.Minimum, Math.Min(_numMv.Maximum, p.Mv));
            _numMhz.Value = Math.Max(_numMhz.Minimum, Math.Min(_numMhz.Maximum, p.Mhz));
            _lblCurve.Text = string.Format("Filled in {0} MHz @ {1} mV (a 2-minute test passed {2} MHz at that voltage). Press Apply.", p.Mhz, p.Mv, p.ProvenMhz);
            ApplyFlat();   // the result buttons apply too (ApplyFlat asks first); Cancel leaves the values filled in
        }

        /// <summary>"X MHz @ Y mV (same speed, roughly N % less power)": the exact values the Use button fills in.</summary>
        private static readonly Color GoodDark = Color.FromArgb(30, 120, 56);
        private void MarkUse(Button b, string name, Smart.Pick p, SavedCurve on)
        {
            bool active = IsApplied(p, on);
            b.Text = active ? "✓ " + name + " (active)" : "Apply: " + name;
            b.BackColor = active ? GoodDark : Line;
            b.FlatAppearance.MouseOverBackColor = b.FlatAppearance.MouseDownBackColor = active ? Good : Hover;
            int w = TextRenderer.MeasureText(b.Text, b.Font).Width + 26;
            b.Width = w;   // fit the text: the row also holds the reapply tick box
        }

        private string PickText(Smart.Pick p)
        {
            string s = string.Format("{0} MHz @ {1} mV", p.Mhz, p.Mv);
            SavedCurve a = AppliedLabCurve();
            string on = IsApplied(p, a) ? "  ✓ applied" : "";
            UsualLoad u = Usual;
            double pw = Smart.PowerVs(p.Mv, p.Mhz, u.RefMv, u.RefMhz);
            if (pw <= 0) return s + "." + on;
            int dMhz = p.Mhz - u.RefMhz, dPw = (int)Math.Round((pw - 1) * 100);
            return s + string.Format(" ({0}, roughly {1} power).", dMhz == 0 ? "same speed" : dMhz.ToString("+0;-0") + " MHz", dPw == 0 ? "the same" : Math.Abs(dPw) + " % " + (dPw < 0 ? "less" : "more")) + on;
        }

        private string GameName(Smart.Pick p) { return p.Mhz + " @ " + p.Mv + (IsApplied(p, AppliedLabCurve()) ? " ✓" : ""); }
        private static string GameText(GameClocks g, bool watts)
        {
            return string.Format(watts ? "light {0} MHz @ {1} mV, {2} W · heavy {3} MHz @ {4} mV, {5} W" : "light {0} MHz @ {1} mV · heavy {3} MHz @ {4} mV", g.LightMhz, g.LightMv, g.LightW, g.HeavyMhz, g.HeavyMv, g.HeavyW);
        }

        private Font _scanFont;

        private string ScanProgressText()
        {
            if (_scan != null && _scan.Running && _scan.StepKind == "GAME" && _scan.StepEnds >= Mono.Now)
            {
                Sample r = _scan.Live;
                return string.Format("Measuring game clocks: {0} · {1} s left{2}", _scan.StepText, Math.Max(0, (int)(_scan.StepEnds - Mono.Now).TotalSeconds),
                    r != null && r.CoreMhz > 0 ? string.Format(" · GPU runs {0} MHz{1}", r.CoreMhz, r.VoltageMv > 0 ? " @ " + r.VoltageMv + " mV" : "") : "");
            }
            ScanPoint cur = _scan != null && _scan.Running ? _scan.Current : null;
            if (cur == null || _scan.StepEnds < Mono.Now.AddSeconds(-2)) return null;   // between steps: keep the engine's own message
            int secs = Math.Max(0, (int)(_scan.StepEnds - Mono.Now).TotalSeconds);
            Sample s = _scan.Live;   // asked and real, side by side
            string real = s != null && s.CoreMhz > 0 ? string.Format(" · GPU runs {0} MHz{1}", s.CoreMhz, s.VoltageMv > 0 ? " @ " + s.VoltageMv + " mV" : "") : "";
            return string.Format("{0} {1} MHz @ {2} mV{5} · {3} s left{4}", _scan.StepKind == "CONFIRM" ? "Confirming" : _scan.StepKind == "COLD" ? "Cold check (cool GPU):" : "Testing",
                _scan.CurrentMhz, cur.VoltageMv, secs, _dry ? " · DRY RUN (curve not changed)" : "", real);
        }

        private void RefreshScanList()
        {
            bool running = _scan != null && _scan.Running;
            if (!running && _btnStopScan != null)
            {
                _btnStopScan.Enabled = false; _btnRestart.Enabled = _journal.HasEntries; _btnProfile.Enabled = _phaseIdx < 0; _btnApply.Enabled = _btnReset.Enabled = _btnPoints.Enabled = _phaseIdx < 0;
                if (_numMax != null) _numMax.Enabled = true;
                if (_numStep != null) { _numStep.Enabled = true; _numFrom.Enabled = _numTo.Enabled = _curve != null && _typicalMv > 0; }
                // "left" also counts finished voltages that a raised ceiling gives room again (StartScan reopens them).
                bool any = _plan.Any(p => p.State != "planned");
                bool left = _plan.Any(p => p.Todo || p.ColdDue || Smart.ProofGone(_plan, p) || Smart.HasRoom(p, Ceiling)) || GamesDue();
                _btnScan.Enabled = left; _btnScan.Text = any && left ? "Continue scan" : "Start scan";
            }
            string prog = ScanProgressText();
            if (prog != null) _lblScan.Text = prog;
            ScanPoint cur = running ? _scan.Current : null;
            var rows = new List<ListViewItem>();
            foreach (ScanPoint p in _plan)
            {
                bool ceiling = p.LimitMhz > 0 && (p.FailMhz == 0 || p.LimitMhz < p.FailMhz);   // stopped by power / heat, not by a crash
                bool more = Smart.StoppedBySetting(p, Ceiling);   // ended at the user's own maximum, not at the GPU's
                string state = cur == p && (_scan.StepKind == "COLD" || _scan.StepKind == "COLDWAIT") ? (_scan.StepKind == "COLD" ? "cold check " + _scan.CurrentMhz : "cooling for cold check")
                    : !p.Finished && cur == p ? (_scan.StepKind == "CONFIRM" ? "confirming " : "testing ") + _scan.CurrentMhz
                    : !p.Scheduled && !p.Finished ? "outside the range" + (p.PassMhz > 0 ? " · ok so far " + p.PassMhz : "")
                    : p.State == "testing" ? "waiting" + (p.PassMhz > 0 ? " · ok so far " + p.PassMhz : "")
                    : p.State == "limited" && p.Untried ? "not tested: can't hold clocks this low"
                    : p.State == "limited" && p.FloorMv > 0 ? "GPU won't go under " + p.FloorMv + " mV"
                    : p.State == "limited" && p.StuckMv > 0 ? "ran at " + p.StuckMv + " mV instead"
                    : p.State == "limited" ? "can't reach it (power limit)"
                    : p.State == "failed" ? "nothing stable"
                    : p.State == "done" ? (more ? "passed +" + Ceiling + ", may go higher" : ceiling ? "power-limited" : "done") + (more ? "" : p.ColdDue ? " · cold check due" : p.NeedsCold ? " · not cold-checked" : p.ColdReached ? " · cold ✓" : " · cold: not reached")
                    : p.State;
                // The Stable column is what is PROVEN at this real voltage (2-minute runs at this voltage or lower), not
                // the row's own search result, which the GPU may have run at a higher voltage.
                int proven = Smart.ProvenAt(_plan, p.VoltageMv);
                bool own = p.ProofList.Any(q => q.Mhz == proven && q.Mv <= p.VoltageMv);
                if (p.Finished && proven > 0)
                {
                    // the cold-check note stays on these rows too, so both views count the same cold checks (audit F-27)
                    string coldNote = p.State != "done" ? "" : p.ColdDue ? " · cold check due" : p.NeedsCold ? "" : p.ColdReached ? " · cold ✓" : "";
                    if (!own) state = coldNote.Length > 0 ? "same as lower" + coldNote : "same as lower voltage";   // short: the column fits ~30 characters
                    if (p.StableMhz > proven && p.LiveMv > p.VoltageMv) state = more ? p.StableMhz + " @ " + p.LiveMv + " mV, may go higher" : (own ? "done" : "as lower") + " · " + p.StableMhz + " needs " + p.LiveMv + " mV";
                }
                // Nothing proven at this voltage or lower: the row's own clock ran at a higher one.
                else if (p.State == "done" && p.StableMhz > 0 && p.LiveMv > p.VoltageMv) state = more ? p.StableMhz + " @ " + p.LiveMv + " mV, may go higher" : p.StableMhz + " needs " + p.LiveMv + " mV";
                // A pass that a later failure contradicts (the same clock, or a lower one, failed at a higher voltage) is
                // not counted any more. Said here, or the row reads "done" next to a lower clock or none (audit FB-01).
                if (p.Finished && p.ProofList.Any(q => q.Mhz > proven && q.Mv <= p.VoltageMv && Smart.Refuted(_plan, q))) state = "voided: failed at a higher mV";
                var it = new ListViewItem(new[] { p.VoltageMv + " mV", p.StockMhz.ToString(), p.Finished && proven > 0 ? proven.ToString() : p.PassMhz > 0 && !p.Finished ? "≥ " + p.PassMhz : "—",
                    p.Finished && proven > 0 && (proven >= p.StockMhz || Smart.StockFailed(_plan, p)) ? (proven - p.StockMhz).ToString("+0;-0;0") : "—", p.Finished && proven > 0 ? ((double)proven / p.VoltageMv).ToString("F2") : "—", state });
                it.ToolTipText = state;   // a long one is cut off in the column
                it.ForeColor = p.State == "done" ? Good : p.State == "failed" ? Accent : p.State == "limited" ? Dim : p.State == "testing" ? Warn : Txt;
                rows.Add(it);
            }
            FillRows(_lvScan, rows);
            // No scroll bar while every row fits; a wide scan range (many voltages) gets one instead of hidden rows.
            UpdateScanScroll();
            Smart.Pick same = Smart.SameSpeed(_plan, Usual.RefMhz, MarginMhz), best = Smart.BestEfficiency(_plan, MarginMhz), max = Smart.MaxOc(_plan, MarginMhz);
            string head = _typicalMv > 0
                ? string.Format("Your usual full load: {0} MHz @ {1} mV. The scan tests {2} voltages from {3} to {4} mV.", _typicalMhz, _typicalMv, _plan.Count(p => p.Scheduled),
                    _plan.Where(p => p.Scheduled).Select(p => p.VoltageMv).FirstOrDefault(), _plan.Where(p => p.Scheduled).Select(p => p.VoltageMv).LastOrDefault())
                : "Profile your GPU first: the scan is planned around the voltage it really runs at.";
            string reco = best == null ? "\nRecommendations appear here after the scan:\n• Same speed, less power: lowest voltage that holds your usual clock, plus the safety margin.\n• Best efficiency: the most MHz per mV (lowest voltage that still clocks high).\n• Max OC: the highest stable clock at the lowest voltage that holds it."
                : "" + (same != null ? "\nSame speed, less power: " + PickText(same) : _typicalMhz > 0 ? "\nSame speed, less power: no voltage passed your " + (Usual.HeavyCounts ? "stock" : "usual") + " clock plus the " + MarginMhz + " MHz margin" : "")
                + "\nBest efficiency: " + PickText(best)
                + "\nMax OC: " + PickText(max);
            // With results the first line says what they are compared with (the range stands in the boxes above): a fifth line
            // does not fit over the buttons at the window's normal size.
            if (best != null && Usual.HeavyCounts) head = string.Format("At stock: {0} MHz under this heavy load, {1} MHz in light games. An applied result caps both.", _heavyMhz, _typicalMhz);
            else if (best != null && CompareNote(max).Length > 0) head = string.Format("Usual full load: {0} MHz @ {1} mV, maybe with a lighter load than the scan: profile again.", _typicalMhz, _typicalMv);
            // measured: what the clocks really are, instead of the rough power estimate
            GameClocks gs = Game(null);
            if (best != null && gs != null && Game(best) != null && Game(max) != null && (same == null || Game(same) != null))
            {
                // one line each (a fifth one is cut off): a narrow window gets them without the watts
                for (int watts = 1; watts >= 0; watts--)
                {
                bool w = watts > 0;
                head = "At stock: " + GameText(gs, w).Replace("light", "light games").Replace("heavy", "heavy games");
                reco = "\n" + (same != null ? "Same speed (" + GameName(same) + "): " + GameText(Game(same), w) : "Same speed: no voltage passed your " + (Usual.HeavyCounts ? "stock" : "usual") + " clock plus the " + MarginMhz + " MHz margin")
                    + "\nBest efficiency (" + GameName(best) + "): " + GameText(Game(best), w) + "\nMax OC (" + GameName(max) + "): " + GameText(Game(max), w);
                if (TextRenderer.MeasureText(head + reco, _lblReco.Font).Width <= _lblReco.Width) break;
                }
            }
            _lblReco.Text = head + reco;
            if (_btnUseSame != null) { _btnUseSame.Visible = same != null && !running; _btnUseBest.Visible = best != null && !running; _btnUseMax.Visible = max != null && !running; _chkAuto2.Visible = _btnUseSame.Visible || _btnUseBest.Visible || _btnUseMax.Visible; _chkAuto.Visible = !_chkAuto2.Visible; bool inScan = (same != null || best != null || max != null) && !running; if (inScan != _autoInScan) { _autoInScan = inScan; Relayout(); } }   // one tick box on screen: next to the results when there are any
            if (_btnUseSame != null)
            {
                // The applied suggestion's button turns green and says so (a check mark in the text was too easy to miss).
                SavedCurve on = AppliedLabCurve();
                MarkUse(_btnUseSame, "same speed", same, on); MarkUse(_btnUseBest, "best efficiency", best, on); MarkUse(_btnUseMax, "max OC", max, on);
                // Relayout's spacing: measuring the old gap after MarkUse changed a width grew it with every shorter label (audit F-05)
                int g = Math.Max(6, _btnProfile.Height / 4);
                _btnUseBest.Left = _btnUseSame.Right + g; _btnUseMax.Left = _btnUseBest.Right + g; _chkAuto2.Left = _btnUseMax.Right + g * 2; FitAuto2();
            }
            FitReco();
        }

        // ---------------- chart ----------------
        private void PaintChart(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            // Margins from the real text size, not fixed 96-dpi pixels: at 150 % the fonts grow and would run into the
            // plot, the legend items into each other (audit N-10).
            Font f = ChartFont;
            float k = UiScale.K, th = f.GetHeight(g);
            int left = (int)(g.MeasureString("4000", f).Width + 16 * k), top = (int)(26 * k + th);
            Rectangle r = new Rectangle(left, top, _chart.Width - left - (int)(20 * k), _chart.Height - top - (int)(2 * th + 10 * k));
            using (var dim = new SolidBrush(Dim)) using (var grid = new Pen(Line))
            {
                g.DrawString("VOLTAGE / FREQUENCY CURVE", ChartBold, dim, 12 * k, 8 * k);
                // Axes come from this GPU's own curve; the fixed numbers only draw an empty grid when no curve was read.
                int vMin = 500, vMax = 1300, fMin = 0, fMax = 3500;
                if (_curve != null && _curve.Count > 1)
                {
                    vMin = _curve[0].VoltageMv / 50 * 50; vMax = (_curve.Last().VoltageMv + 49) / 50 * 50;
                    if (vMax <= vMin) vMax = vMin + 50;
                    fMax = ((_curve.Max(p => Math.Max(p.BaseMhz, p.FreqMhz)) + Math.Max(0, Ceiling)) / 500 + 1) * 500;
                }
                Func<int, float> X = v => r.Left + (float)(v - vMin) / (vMax - vMin) * r.Width;
                Func<int, float> Y = mhz => r.Bottom - (float)(mhz - fMin) / (fMax - fMin) * r.Height;
                for (int v = vMin; v <= vMax; v += 50) { g.DrawLine(grid, X(v), r.Top, X(v), r.Bottom); if (v % 100 == 0) g.DrawString(v + "", f, dim, X(v) - g.MeasureString(v + "", f).Width / 2, r.Bottom + 3 * k); }
                for (int m = 0; m <= fMax; m += 500) { g.DrawLine(grid, r.Left, Y(m), r.Right, Y(m)); g.DrawString(m + "", f, dim, r.Left - 6 * k - g.MeasureString(m + "", f).Width, Y(m) - th / 2); }
                g.DrawString("mV", f, dim, r.Right - g.MeasureString("mV", f).Width, r.Bottom + 3 * k + th);

                if (_curve != null && _curve.Count > 1)
                {
                    var stock = _curve.Where(p => p.VoltageMv >= vMin).Select(p => new PointF(X(p.VoltageMv), Y(p.BaseMhz))).ToArray();
                    var eff = _curve.Where(p => p.VoltageMv >= vMin).Select(p => new PointF(X(p.VoltageMv), Y(p.FreqMhz))).ToArray();
                    using (var pen = new Pen(Color.FromArgb(110, 110, 125), 1.5f * k) { DashStyle = DashStyle.Dash }) g.DrawLines(pen, stock);
                    using (var pen = new Pen(Blue, 2f * k)) g.DrawLines(pen, eff);
                }
                // usual full-load point and planned / tested scan points
                foreach (ScanPoint p in _plan)
                {
                    float px = X(p.VoltageMv);
                    using (var pen = new Pen(Color.FromArgb(90, Warn)) { DashStyle = DashStyle.Dot }) g.DrawLine(pen, px, r.Top, px, r.Bottom);
                    int prov = p.Finished ? Smart.ProvenAt(_plan, p.VoltageMv) : 0;   // what is proven at this real voltage
                    if (prov > 0) using (var b = new SolidBrush(Good)) g.FillEllipse(b, px - 4 * k, Y(prov) - 4 * k, 8 * k, 8 * k);
                    else if (p.PassMhz > 0) using (var pen = new Pen(Good, 1.5f * k)) g.DrawEllipse(pen, px - 4 * k, Y(p.PassMhz) - 4 * k, 8 * k, 8 * k);
                    if (p.FailMhz > 0) using (var pen = new Pen(Accent, 2f * k)) { float fy = Y(p.FailMhz), d = 4 * k; g.DrawLine(pen, px - d, fy - d, px + d, fy + d); g.DrawLine(pen, px - d, fy + d, px + d, fy - d); }
                    if (p.LimitMhz > 0) using (var pen = new Pen(Dim, 2f * k)) g.DrawLine(pen, px - 5 * k, Y(p.LimitMhz), px + 5 * k, Y(p.LimitMhz));   // ceiling: not reachable
                }
                ScanPoint now = _scan != null && _scan.Running ? _scan.Current : null;
                if (now != null)
                    using (var pen = new Pen(Warn, 2f * k)) g.DrawEllipse(pen, X(now.VoltageMv) - 7 * k, Y(_scan.CurrentMhz) - 7 * k, 14 * k, 14 * k);
                if (_typicalMv > 0)
                    using (var b = new SolidBrush(Warn)) { g.FillRectangle(b, X(_typicalMv) - 5 * k, Y(_typicalMhz) - 5 * k, 10 * k, 10 * k); g.DrawString("usual full load", f, b, X(_typicalMv) + 8 * k, Y(_typicalMhz) - th); }
                if (Usual.HeavySlower)
                    using (var b = new SolidBrush(Warn)) { g.FillRectangle(b, X(_heavyMv) - 5 * k, Y(_heavyMhz) - 5 * k, 10 * k, 10 * k); g.DrawString("heavy load", f, b, X(_heavyMv) + 8 * k, Y(_heavyMhz) + 6 * k); }
                using (var b = new SolidBrush(Color.FromArgb(70, Accent)))
                    foreach (Sample s in _history) if (s.VoltageMv >= vMin && s.CoreMhz > 0) g.FillEllipse(b, X(s.VoltageMv) - 2.5f * k, Y(s.CoreMhz) - 2.5f * k, 5 * k, 5 * k);
                if (_last != null && _last.VoltageMv >= vMin && _last.CoreMhz > 0)
                    using (var b = new SolidBrush(Accent)) g.FillEllipse(b, X(_last.VoltageMv) - 6 * k, Y(_last.CoreMhz) - 6 * k, 12 * k, 12 * k);

                // legend: on the title row, right-aligned, each item as wide as its text
                var items = new[] { new KeyValuePair<Color, string>(Color.FromArgb(110, 110, 125), "stock"), new KeyValuePair<Color, string>(Blue, "current curve"),
                                    new KeyValuePair<Color, string>(Accent, "live"), new KeyValuePair<Color, string>(Good, "stable (scan)") };
                float gap = 14 * k, total = 0;
                foreach (var it in items) total += 13 * k + g.MeasureString(it.Value, f).Width + gap;
                float lx = r.Right - total + gap, ly = 8 * k;
                foreach (var it in items) { Legend(g, f, k, lx, ly, it.Key, it.Value); lx += 13 * k + g.MeasureString(it.Value, f).Width + gap; }
            }
        }

        private static void Legend(Graphics g, Font f, float k, float x, float y, Color c, string t)
        {
            float h = f.GetHeight(g);
            using (var b = new SolidBrush(c)) { g.FillRectangle(b, x, y + h / 2 - 2 * k, 10 * k, 4 * k); g.DrawString(t, f, b, x + 13 * k, y); }
        }
    }
}
