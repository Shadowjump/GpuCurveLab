using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>One number in an options window: label, unit, limits, the value now and the default.</summary>
    internal sealed class OptionRow
    {
        public readonly string Label, Unit, Note; public readonly int Min, Max, Step, Default;
        public int Value;
        public OptionRow(string label, string unit, int min, int max, int step, int value, int dflt, string note)
        {
            Label = label; Unit = unit; Min = min; Max = Math.Max(min, max); Step = step; Note = note;
            Default = Math.Max(Min, Math.Min(Max, dflt)); Value = Math.Max(Min, Math.Min(Max, value));
        }
    }

    /// <summary>The auto-tuner's voltage range (scan card and Settings) and the options windows of both scans.</summary>
    internal sealed partial class LabForm
    {
        private NumericUpDown _numFrom, _numTo, _numStep;
        private Label _lblFrom, _lblTo, _lblEvery, _lblStepUnit;
        private ScanRange _range = LabSettings.LoadRange();
        private ScanTuning _tune = LabSettings.LoadScanTuning();
        private bool _rangeFilling;   // the boxes are being set by the lab, not by the user

        private void BuildRange(Panel scan)
        {
            _lblFrom = Note("Voltages", new Point(586, 64), 60, 20); _lblTo = Note("to", new Point(710, 64), 20, 20);
            _lblEvery = Note("mV, every", new Point(800, 64), 60, 20); _lblStepUnit = Note("mV", new Point(930, 64), 30, 20);
            foreach (Label l in new[] { _lblFrom, _lblTo, _lblEvery, _lblStepUnit }) { l.AutoSize = true; scan.Controls.Add(l); }
            _numFrom = Num(new Point(640, 61), 0, 2000, 0); _numTo = Num(new Point(730, 61), 0, 2000, 0);
            _numStep = Num(new Point(870, 61), ScanRange.MinStepMv, ScanRange.MaxStepMv, _range.StepMv);
            _numFrom.Increment = _numTo.Increment = 25; _numStep.Increment = 1; _numStep.Width = 54; _numFrom.Width = _numTo.Width = 62;
            foreach (NumericUpDown n in new[] { _numFrom, _numTo, _numStep }) scan.Controls.Add(n);
            _numFrom.AccessibleName = "Scan from voltage (mV)"; _numTo.AccessibleName = "Scan to voltage (mV)"; _numStep.AccessibleName = "Voltage step (mV)";
            var tip = new ToolTip { AutoPopDelay = 30000 };
            foreach (Control c in new Control[] { _numFrom, _numTo }) tip.SetToolTip(c, RangeNote);
            tip.SetToolTip(_numStep, StepNote);
            _numFrom.ValueChanged += delegate { RangeChanged(_numFrom); };
            _numTo.ValueChanged += delegate { RangeChanged(_numTo); };
            _numStep.ValueChanged += delegate { RangeChanged(_numStep); };
        }

        private const string RangeNote = "Which voltages the scan tests. At first: 200 mV under your usual full-load voltage up to it.\nLower finds settings that use less power; far above the usual voltage the GPU rarely runs.";
        private const string StepNote = "25 is the normal step, 12 also tests the voltages between, 5 tests every point of the curve.\nEach voltage takes about 5-12 minutes.";

        /// <summary>The automatic range for this GPU: what the boxes show until the user changes them.</summary>
        private int AutoFrom { get { return _typicalMv - Math.Max(Search.MinBelowUsualMv, _range.BelowUsualMv); } }

        private void RangeChanged(NumericUpDown by)
        {
            if (_rangeFilling || _curve == null || _typicalMv <= 0) return;
            if (_numFrom.Value > _numTo.Value)   // never an empty range: the other end follows
            {
                _rangeFilling = true;
                try { if (by == _numFrom) _numTo.Value = _numFrom.Value; else _numFrom.Value = _numTo.Value; } finally { _rangeFilling = false; }
            }
            int from = (int)_numFrom.Value, to = (int)_numTo.Value;
            // an end left at its automatic value stays automatic: it follows the next profile
            _range.FromMv = from == ClampTo(_numFrom, AutoFrom) ? 0 : from;
            _range.ToMv = to == ClampTo(_numTo, _typicalMv) ? 0 : to;
            if (by == _numStep) { _range.StepMv = (int)_numStep.Value; LabSettings.SaveStepMv(_range.StepMv); }
            else LabSettings.SaveRange(_range.FromMv, _range.ToMv);
            // Results are keyed by voltage: nothing is lost, this only decides which voltages are tested.
            if (_scan == null || !_scan.Running) { RebuildPlan(); RefreshScanList(); }
            _chart.Invalidate();
        }

        private static int ClampTo(NumericUpDown n, int v) { return (int)Math.Max(n.Minimum, Math.Min(n.Maximum, v)); }

        /// <summary>Puts the range in use into the boxes (after a profile, or a curve read).</summary>
        private void ShowRange()
        {
            if (_numFrom == null) return;
            bool ok = _curve != null && _curve.Count > 1 && _typicalMv > 0;
            _numFrom.Enabled = _numTo.Enabled = ok && !(_scan != null && _scan.Running);
            if (!ok) return;
            _rangeFilling = true;
            try
            {
                // the bottom of the curve is one idle clock at many voltages: nothing to search under its last point
                int floor = _curve[0].VoltageMv, low = _curve.Min(p => p.BaseMhz);
                foreach (CurvePoint p in _curve) if (p.BaseMhz <= low + Search.FineMhz) floor = p.VoltageMv; else break;
                floor = Math.Min(floor, Math.Max(_curve[0].VoltageMv, AutoFrom));
                int top = Math.Max(_curve.Last().VoltageMv, _typicalMv);
                foreach (NumericUpDown n in new[] { _numFrom, _numTo }) { n.Minimum = 0; n.Maximum = top; n.Value = Math.Max(floor, Math.Min(top, n.Value)); n.Minimum = floor; }
                _numFrom.Value = ClampTo(_numFrom, _range.FromMv > 0 ? _range.FromMv : AutoFrom);
                _numTo.Value = ClampTo(_numTo, _range.ToMv > 0 ? _range.ToMv : _typicalMv);
            }
            finally { _rangeFilling = false; }
        }

        private string RangeText()
        {
            List<ScanPoint> p = _plan.Where(q => q.Scheduled).ToList();
            return p.Count == 0 ? "no voltages" : string.Format("{0} voltages {1}-{2} mV ({3}), every {4} mV", p.Count, p[0].VoltageMv, p.Last().VoltageMv,
                _range.FromMv > 0 || _range.ToMv > 0 ? "set by the user" : "automatic", _range.StepMv);
        }

        /// <summary>Minutes one voltage takes: 5 short tests and a confirm when all goes well, 12 and 3 when it doesn't (issue 4's
        /// laptop: 11-13 minutes).</summary>
        private int MinutesLow { get { return (int)Math.Ceiling((5 * _tune.StepSeconds + _tune.ConfirmSeconds + ScanEngine.HeavySeconds) / 60.0); } }
        private int MinutesHigh { get { return (int)Math.Ceiling((12 * _tune.StepSeconds + 3 * (_tune.ConfirmSeconds + ScanEngine.HeavySeconds)) / 60.0); } }

        private void ShowScanOptions(Form owner)
        {
            if (_scan != null && _scan.Running) return;
            var d = new ScanTuning();
            var rows = new[]
            {
                new OptionRow("Step while climbing", "MHz", 15, 60, 15, _tune.CoarseMhz, d.CoarseMhz, "The last steps are always 15 MHz: one clock step of the GPU, there is nothing between."),
                new OptionRow("Lowest clock: stock −", "MHz", 60, 900, 15, _tune.MaxBelowMhz, d.MaxBelowMhz, "How far down it searches before it gives up on a voltage."),
                new OptionRow("Each test", "s", 30, 600, 10, _tune.StepSeconds, d.StepSeconds, null),
                new OptionRow("Final confirm run", "s", 120, 3600, 30, _tune.ConfirmSeconds, d.ConfirmSeconds, "Only clocks that pass this are recommended. Longer finds more, but takes longer at every voltage."),
            };
            if (!ShowOptions(owner, "Auto-tuner test options", "Results you already have are kept. Steps can only be made smaller and tests longer than the defaults: big jumps can freeze the PC and short tests miss errors.", rows)) return;
            _tune = new ScanTuning { CoarseMhz = rows[0].Value, MaxBelowMhz = rows[1].Value, StepSeconds = rows[2].Value, ConfirmSeconds = rows[3].Value }.Clamp();
            LabSettings.SaveScanTuning(_tune);
        }

        /// <summary>A small window with one number per row, "Defaults", OK and Cancel. True = OK (the rows hold the new values).</summary>
        private bool ShowOptions(Form owner, string title, string intro, OptionRow[] rows)
        {
            int wrap = S(430);
            using (var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, BackColor = Card, ForeColor = Txt, Font = SFont,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 0, S(18), S(16)) })
            {
                f.HandleCreated += delegate { try { int on = 1; DwmSetWindowAttribute(f.Handle, 20, ref on, 4); } catch { } };   // dark title bar
                var t = new TableLayoutPanel { Location = new Point(S(18), S(14)), ColumnCount = 3, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Card };
                f.Controls.Add(t);
                Func<string, Color, Label> text = (s, c) => new Label { Text = s, ForeColor = c, Font = SFont, AutoSize = true, MaximumSize = new Size(wrap, 0), BackColor = Color.Transparent };
                Action<Control, int> wide = (c, y) => { t.Controls.Add(c, 0, y); t.SetColumnSpan(c, 3); };
                int r = 0;
                Label head = text(intro, Dim); head.Margin = new Padding(0, 0, 0, S(6)); wide(head, r++);
                var boxes = new List<NumericUpDown>();
                foreach (OptionRow o in rows)
                {
                    Label l = text(o.Label, Txt); l.Margin = new Padding(0, S(9), S(14), 0); t.Controls.Add(l, 0, r);
                    var n = new NumericUpDown { Minimum = o.Min, Maximum = o.Max, Increment = o.Step, Value = o.Value, Width = S(80), BackColor = Bg, ForeColor = Txt, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, S(6), S(6), 0), AccessibleName = o.Label + " (" + o.Unit + ")" };
                    boxes.Add(n); t.Controls.Add(n, 1, r);
                    Label u = text(o.Unit, Txt); u.Margin = new Padding(0, S(9), 0, 0); t.Controls.Add(u, 2, r++);
                    if (o.Note != null) { Label note = text(o.Note, Dim); note.Margin = new Padding(0, S(1), 0, S(2)); wide(note, r++); }
                }
                var bar = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, S(14), 0, 0), BackColor = Card };
                Button ok = SBtn("OK", Accent), cancel = SBtn("Cancel", Line), dflt = SBtn("Defaults", Line);
                foreach (Button b in new[] { ok, cancel, dflt }) { SizeButton(b); b.Margin = new Padding(0, 0, S(8), 0); bar.Controls.Add(b); }
                ok.DialogResult = DialogResult.OK; cancel.DialogResult = DialogResult.Cancel;
                dflt.Click += delegate { for (int i = 0; i < rows.Length; i++) boxes[i].Value = rows[i].Default; };
                wide(bar, r);
                f.AcceptButton = ok; f.CancelButton = cancel;
                ShotAndClose(f, "options-shot.png");
                f.Load += delegate { UiScale.KeepOnScreen(f); };
                if (f.ShowDialog(owner) != DialogResult.OK) return false;
                for (int i = 0; i < rows.Length; i++) rows[i].Value = (int)boxes[i].Value;
                return true;
            }
        }

        /// <summary>Debug (--openoptions): a picture of the window, then close it.</summary>
        private void ShotAndClose(Form f, string file)
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--openoptions") < 0) return;
            f.Shown += delegate
            {
                var t = new Timer { Interval = 500 };
                t.Tick += delegate
                {
                    t.Stop(); t.Dispose();
                    using (var bm = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bm, new Rectangle(Point.Empty, f.Size)); bm.Save(System.IO.Path.Combine(_dir, file)); }
                    f.Close();
                };
                t.Start();
            };
        }
    }
}
