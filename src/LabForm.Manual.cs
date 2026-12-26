using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// "Manual overclock…" in both views: one core and one memory offset for the whole GPU, as in the usual tuning tools. It takes the place of
    /// everything the lab had applied (curve, clock cap, memory offset); applying one of the lab's curves takes its place again. Saved in
    /// gpu-curve.txt (SavedCurve.Manual), so the crash guard, the startup reapply and the watch for outside changes work as for a curve.
    /// </summary>
    internal sealed partial class LabForm
    {
        private const string ManualName = "Manual overclock…", ManualOn = "✓ Manual overclock…";
        private const int ManualCoreMhz = 500, ManualMemMhz = 3000;   // the sliders end here, or where the driver does
        private Button _btnManual, _s3Manual;

        private Button ManualButton(Button b) { b.Click += delegate { ShowManual(); }; return b; }

        /// <summary>Twice a second: green while a manual overclock is on.</summary>
        private void ManualButtons()
        {
            bool on = AppliedManual() != null, can = !LabBusy && !MemScanRunning && _blocked == null && _curve != null;
            foreach (Button b in new[] { _btnManual, _s3Manual })
            {
                if (b == null) continue;
                string t = on ? ManualOn : ManualName; Color c = on ? GoodDark : Line;
                if (b.Text != t) b.Text = t;
                if (b.BackColor != c) { b.BackColor = c; b.FlatAppearance.MouseOverBackColor = b.FlatAppearance.MouseDownBackColor = on ? Good : Hover; }
                if (b.Enabled != can) b.Enabled = can;
            }
        }

        /// <summary>The manual overclock in effect, null = none (also when another tool changed it).</summary>
        private SavedCurve AppliedManual()
        {
            SavedCurve c = SavedNow(); if (!c.Manual || _curve == null) return null;
            if (c.Core != 0 ? !OursOnGpu() : !_memOk || _memNow == 0 || _memNow != c.MemMhz) return null;
            c = c.Copy(); if (_memOk) c.MemMhz = _memNow; return c;
        }

        /// <summary>What to call a setting: "2805 MHz @ 885 mV", "core +150 MHz, memory +500 MHz".</summary>
        internal static string SettingText(SavedCurve c)
        {
            string mem = c.MemMhz != 0 ? "memory " + c.MemMhz.ToString("+0;-0") + " MHz" : "", core = c.Mv > 0 ? c.Mhz + " MHz @ " + c.Mv + " mV" : c.Core != 0 ? "core " + c.Core.ToString("+0;-0") + " MHz" : "";
            return core + (core != "" && mem != "" ? ", " : "") + mem;
        }

        private void ShowManual()
        {
            if (Blocked() || _curve == null || LabBusy || MemScanRunning) return;
            ReadCurve(); ReadMemory(); if (_curve == null) return;
            SavedCurve on = AppliedManual(); int wrap = S(470), top = _curve.Max(p => p.BaseMhz);
            int cMin = Math.Max(-ManualCoreMhz, _rangeMin < 0 ? _rangeMin : -ManualCoreMhz), cMax = Math.Min(ManualCoreMhz, _rangeMax > 0 ? _rangeMax : ManualCoreMhz);
            int mMin = _memOk ? Math.Max(-1000, _memMin) : 0, mMax = _memOk ? Math.Min(ManualMemMhz, _memMax) : 0;
            using (var f = new Form { Text = "Manual overclock", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent,
                BackColor = Card, ForeColor = Txt, Font = SFont, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 0, S(18), S(16)) })
            {
                f.HandleCreated += delegate { try { int dark = 1; DwmSetWindowAttribute(f.Handle, 20, ref dark, 4); } catch { } };
                var col = new FlowLayoutPanel { Location = new Point(S(18), S(14)), FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Card }; f.Controls.Add(col);
                Func<string, Color, Font, int, Label> text = (t, c, fnt, above) => { var l = new Label { Text = t, ForeColor = c, Font = fnt, AutoSize = true, MaximumSize = new Size(wrap, 0), BackColor = Color.Transparent, Margin = new Padding(0, above, 0, 0) }; col.Controls.Add(l); return l; };
                text("Adds the same MHz at every voltage, as in other overclocking tools. It replaces everything the lab has applied: the curve and the memory clock. The power limit stays as it is.", Txt, SFont, 0);
                text("These clocks are not tested by the scan. Go up in small steps and run the Stress test after each one.", Warn, SFont, S(6));
                Func<string, int, int, int, int, bool, Func<int, string>, NumericUpDown> line = (name, min, max, step, now, can, says) =>
                {
                    text(name, Dim, SStep, S(14));
                    var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, S(4), 0, 0), BackColor = Card };
                    now = Math.Max(min, Math.Min(max, now));
                    var bar = new DarkSlider { Minimum = min, Maximum = max, Step = step, Value = now, Size = new Size(S(320), S(28)), Enabled = can, Margin = new Padding(0, 0, S(12), 0), BackColor = Card, ForeColor = Accent, Track = Line, AccessibleName = name };
                    var num = new NumericUpDown { Minimum = min, Maximum = max, Increment = step, Value = now, Width = S(80), BackColor = Bg, ForeColor = Txt, BorderStyle = BorderStyle.FixedSingle, Enabled = can, Margin = new Padding(0, S(1), S(4), 0), AccessibleName = name };
                    var unit = new Label { Text = "MHz", AutoSize = true, ForeColor = Txt, Font = SFont, BackColor = Color.Transparent, Margin = new Padding(0, S(4), 0, 0) };
                    row.Controls.AddRange(new Control[] { bar, num, unit }); col.Controls.Add(row);
                    Label then = text(can ? says(now) : "Not adjustable on this GPU.", Dim, SFont, S(2));
                    bar.ValueChanged += delegate { if (num.Value != bar.Value) num.Value = bar.Value; };
                    num.ValueChanged += delegate { bar.Value = (int)num.Value; then.Text = says((int)num.Value); };
                    return num;
                };
                NumericUpDown core = line("CORE CLOCK", cMin, cMax, Search.FineMhz, on != null ? on.Core : 0, true, v => string.Format("Top of the curve: {0} MHz{1}", top, v == 0 ? ", stock" : " → " + (top + v) + " MHz"));
                NumericUpDown mem = line("MEMORY CLOCK", mMin, mMax, 50, _memOk ? _memNow : 0, _memOk, v => string.Format("Full speed: {0} MHz{1}", _memBase, v == 0 ? ", stock" : " → " + (_memBase + v) + " MHz"));
                Label state = text("", Good, SBold, S(14));
                Action show = delegate
                {
                    SavedCurve m = AppliedManual(), lab = m == null ? AppliedLabCurve() : null; bool edited = _curve != null && _curve.Any(p => p.OffsetMhz != 0);
                    state.ForeColor = m != null ? Good : Txt;
                    state.Text = m != null ? "On now: " + SettingText(m) + "." + (_chkAuto.Checked ? " It comes back after a reboot or wake." : " It is gone after a reboot (tick Reapply at startup / wake to keep it).")
                        : lab != null ? "On now: the lab's curve, " + SettingText(lab) + ". Apply replaces it." : edited || _memOk && _memNow != 0 ? "On now: another setting. Apply replaces it." : "On now: stock.";
                };
                show();
                Button go = SBtn("Apply", Accent), reset = SBtn("Reset to stock", Line), close = SBtn("Close", Line);
                var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, S(12), 0, 0), BackColor = Card };
                foreach (Button b in new[] { go, reset, close }) { SizeButton(b); b.Margin = new Padding(0, 0, S(8), 0); buttons.Controls.Add(b); } col.Controls.Add(buttons);
                go.Click += delegate { f.ActiveControl = go; ApplyManual((int)core.Value, (int)mem.Value, f); show(); };   // the focus leaves the box first: a typed number counts
                reset.Click += delegate { core.Value = 0; mem.Value = 0; if (_dry) return; ResetCurve(); show(); };
                close.DialogResult = DialogResult.Cancel; f.CancelButton = close;
                f.Load += delegate { UiScale.KeepOnScreen(f); };
                f.ShowDialog(this);
            }
        }

        /// <summary>Marker first, then stock, memory, core: a memory write wipes the core offsets, so the core comes last. Anything that fails ends at stock.</summary>
        private bool ApplyManual(int core, int mem, IWin32Window owner)
        {
            if (_dry || _blocked != null || LabBusy || MemScanRunning || _curve == null) return false;
            if (core == 0 && mem == 0) { ResetCurve(); return true; }
            if (core > Search.DefaultMaxAboveStockMhz && MessageBox.Show(owner, string.Format("Set the core to +{0} MHz?\n\nMost GPUs crash far below that: the screen goes black for a few seconds or, rarely, the PC freezes. Save your work first.", core),
                    "Manual overclock", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return false;
            SavedCurve prev = CurveStore.Load(); CurvePoint top = _curve.Last();
            var want = new SavedCurve { Manual = true, Core = core, MemMhz = mem, StandMv = core != 0 ? top.VoltageMv : 0, StandMhz = core != 0 ? top.BaseMhz + core : 0, Auto = _chkAuto.Checked, Pending = true };
            GuardSignal.Hold();
            if (!CurveStore.Save(want)) { GuardSignal.Release(); MessageBox.Show(owner, "Could not write gpu-curve.txt (the crash guard needs it).\n\nNothing was changed.", "Manual overclock"); return false; }
            string problem = NvCurve.ResetToStock() ? null : NvCurve.LastError;
            if (problem == null && _memOk && !NvCurve.SetMemOffset(mem)) problem = "memory clock: " + NvCurve.LastError;
            if (problem == null && core != 0) CurveApply.Write(want, _plan, out problem);
            if (problem != null)
            {
                bool stock = NvCurve.ResetToStock() & (!_memOk || NvCurve.SetMemOffset(0));
                prev.Pending = false; CurveStore.Save(prev); _guard.Stop(); GuardSignal.Release();
                NoteLive(); ReadCurve(); ReadMemory(); RefreshScanList();
                MessageBox.Show(owner, "Could not apply: " + problem + ".\n\n" + (stock ? "Nothing was applied: the GPU is at stock." : "The GPU could not be set to stock either: restart the PC."), "Manual overclock"); return false;
            }
            _guard.Stop(); _guard.Start();
            NoteLive(); if (_outCard) HideOutside();
            ReadMemory(); ReadCurve(); RefreshScanList(); return true;   // the curve's text names the memory clock too
        }
    }

    /// <summary>A flat slider for the dark windows: the filled part starts at 0.</summary>
    internal sealed class DarkSlider : Control
    {
        public int Minimum, Maximum = 100, Step = 1; public Color Track; private int _v;
        public event EventHandler ValueChanged;
        public DarkSlider() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true); Cursor = Cursors.Hand; }
        public int Value { get { return _v; } set { int v = Math.Max(Minimum, Math.Min(Maximum, value)); if (v == _v) return; _v = v; Invalidate(); if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); } }
        private int Knob { get { return Height / 2 - 2; } }
        private float X(int v) { return Knob + 1 + (Width - 2f * Knob - 2) * (Maximum > Minimum ? (float)(v - Minimum) / (Maximum - Minimum) : 0); }

        /// <summary>The value under a mouse position, on a step counted from 0 (the ends always count).</summary>
        internal int At(int x) { double v = Minimum + (double)(x - Knob - 1) / Math.Max(1, Width - 2 * Knob - 2) * (Maximum - Minimum); return v <= Minimum ? Minimum : v >= Maximum ? Maximum : Math.Max(Minimum, Math.Min(Maximum, (int)Math.Round(v / Step) * Step)); }
        protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) Value = At(e.X); base.OnMouseDown(e); }
        protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Value = At(e.X); base.OnMouseMove(e); }
        protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Left) Value -= Step; else if (e.KeyCode == Keys.Right) Value += Step; base.OnKeyDown(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; float y = Height / 2f, zero = X(Math.Max(Minimum, Math.Min(Maximum, 0))), at = X(_v), w = Math.Max(2f, Height / 7f);
            Color fill = Enabled ? ForeColor : Track;
            using (var p = new Pen(Track, w) { StartCap = LineCap.Round, EndCap = LineCap.Round }) { g.DrawLine(p, X(Minimum), y, X(Maximum), y); p.Color = fill; if (Math.Abs(at - zero) > 1) g.DrawLine(p, zero, y, at, y); }
            using (var p = new Pen(Track, 2)) g.DrawLine(p, zero, 2, zero, Height - 3);
            using (var b = new SolidBrush(fill)) g.FillEllipse(b, at - Knob, y - Knob, 2 * Knob, 2 * Knob);
            if (Focused) using (var p = new Pen(Color.White, 1.5f)) g.DrawEllipse(p, at - Knob, y - Knob, 2 * Knob, 2 * Knob);
        }
    }
}
