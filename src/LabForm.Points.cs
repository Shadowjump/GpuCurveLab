using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// Safety margin + point editor, shared by the released window and the beta UI (both fork LabForm.cs; this file is
    /// not forked). The forks only place the controls: BuildPointsControls makes them, the layout puts them in the curve
    /// card, the beta Settings window twins them. Everything an Apply writes goes through ApplyCurve.
    /// Point editor = lower ONLY: a point can be pulled under the clock the lab curve gives it, never above, so every
    /// clock the GPU can run is still one the scan proved (or stock). Off by default (settings: pointedit).
    /// </summary>
    internal sealed partial class LabForm
    {
        private Label _lblMargin, _lblMarginUnit;
        private NumericUpDown _numMargin;
        private CheckBox _chkPoints;
        private Button _btnPoints;
        private int _margin = LabSettings.LoadMarginMhz();

        /// <summary>The safety margin for the recommendations and the next Apply (an applied curve keeps its own).</summary>
        private int MarginMhz { get { return _margin; } }

        /// <summary>True when applying p would write the curve that is applied now: the same flat point, the same margin,
        /// and the same hand-lowered points (an Apply keeps them only while the Point editor is on). A raised margin
        /// thus turns "✓ active" back into "Apply".</summary>
        private bool IsApplied(Smart.Pick p, SavedCurve on)
        {
            return p != null && on != null && on.Mv == p.Mv && on.Mhz == p.Mhz && on.Margin == _margin
                && (on.Lowered.Count == 0 || (_chkPoints != null && _chkPoints.Checked));
        }

        private void BuildPointsControls(Panel card)
        {
            _lblMargin = Note("margin", new Point(320, 88), 50, 20); _lblMargin.AutoSize = true;
            _numMargin = Num(new Point(370, 85), Search.DefaultMarginMhz, Search.MaxMarginMhz, _margin); _numMargin.Increment = 15; _numMargin.Width = 58;
            _lblMarginUnit = Note("MHz", new Point(430, 88), 30, 20); _lblMarginUnit.AutoSize = true;
            var tip = new ToolTip { AutoPopDelay = 30000 };
            string why = "Safety margin: applied clocks sit this far under what the scan's 2-minute runs proved, at every voltage.\n" +
                "15 MHz (one clock step) is the default. If games crash on the applied curve, raise it to 30 or 45.\n" +
                "Changes the recommendations and the next Apply; the curve already applied keeps its margin.";
            foreach (Control c in new Control[] { _lblMargin, _numMargin, _lblMarginUnit }) tip.SetToolTip(c, why);
            _numMargin.ValueChanged += delegate
            {
                int m = Search.ClampMargin((int)_numMargin.Value);
                if (m != (int)_numMargin.Value) { _numMargin.Value = m; return; }   // typed 20 → 15: this handler runs again with 15
                if (m == _margin) return;
                _margin = m; LabSettings.SaveMarginMhz(m);
                if (_scan == null || !_scan.Running) RefreshScanList();
            };

            _chkPoints = new CheckBox { Text = "Point editor", Checked = LabSettings.LoadPointEditor(), AutoSize = true, ForeColor = Txt, BackColor = Color.Transparent, Location = new Point(12, 190) };
            tip.SetToolTip(_chkPoints, "Lets you pull single points of the applied curve down by hand (never above what the scan proved).\n" +
                "Use it when one voltage crashes in a game while the rest is fine. Off: the lab curve is used as it is.");
            _btnPoints = Btn("Edit…", new Point(130, 186), 60, Line);
            _btnPoints.Visible = false; _chkPoints.Visible = false;   // Relayout shows them once the scan has results
            _btnPoints.Click += delegate { ShowPointEditor(); };
            _chkPoints.CheckedChanged += delegate
            {
                LabSettings.SavePointEditor(_chkPoints.Checked);
                if (_scan == null || !_scan.Running) RefreshScanList();   // the "applied" marks depend on it (IsApplied)
                Relayout();   // shows / hides "Edit…"
            };
            foreach (Control c in new Control[] { _lblMargin, _numMargin, _lblMarginUnit, _chkPoints, _btnPoints }) card.Controls.Add(c);

            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--openpoints") > 0)   // debug: picture of the editor (no GPU writes), then close it
            {
                var t = new Timer { Interval = 3000 };
                t.Tick += delegate { t.Stop(); ShowPointEditor(); };
                Shown += delegate { t.Start(); };
            }
        }

        /// <summary>Lowered points kept for an Apply from the main window: only with the editor on, only under the new anchor.</summary>
        private SortedDictionary<int, int> KeptLowered(SavedCurve saved, int anchorMv)
        {
            var d = new SortedDictionary<int, int>();
            if (_chkPoints != null && _chkPoints.Checked && saved != null)
                foreach (KeyValuePair<int, int> e in saved.Lowered) if (e.Key < anchorMv) d[e.Key] = e.Value;
            return d;
        }

        /// <summary>The one Apply of the window (flat-curve Apply, recommendations, point editor): write and check it, then
        /// save it for the startup / wake reapply and start the crash-guard window.</summary>
        private bool ApplyCurve(SavedCurve want, IWin32Window owner)
        {
            // The crash-guard marker goes to disk BEFORE the curve (like the reapply and the memory Apply): a PC that
            // freezes during the write then counts against this curve at the next start. A failed write puts the
            // previous file back.
            if (_blocked != null || LabBusy) return false;   // every caller checks too; this is the last line (audit F-03)
            SavedCurve prev = CurveStore.Load();
            // A manual overclock is one setting: its memory clock goes with it. The memory window's own (tested) offset stays with a curve.
            bool dropMem = prev.Manual && !want.Manual && want.MemMhz != 0; if (dropMem) want.MemMhz = 0;
            GuardSignal.Hold();   // up before the marker: a wake reapply that reads the marker now knows the lab is alive (audit FB-02)
            want.Auto = _chkAuto.Checked; want.Pending = true; want.Note = "";
            if (!CurveStore.Save(want)) { GuardSignal.Release(); MessageBox.Show(owner, "Could not write gpu-curve.txt (the crash guard needs it).\n\nNothing was applied.", "Apply curve"); return false; }
            string problem;
            bool ok = !dropMem || NvCurve.SetMemOffset(0);
            if (ok) ok = CurveApply.Write(want, _plan, out problem); else { problem = "the memory clock could not be set to stock: " + NvCurve.LastError; NvCurve.ResetToStock(); }
            ReadCurve(); if (dropMem) ReadMemory();
            if (!ok)
            {
                prev.Pending = false; CurveStore.Save(prev);
                NoteLive();   // a failed write ends at stock
                _guard.Stop(); GuardSignal.Release();
                MessageBox.Show(owner, "Could not apply: " + problem + ".\n\nNothing was applied: the curve is stock.", "Apply curve");
                return false;
            }
            _guard.Stop(); _guard.Start();
            CurvePoint at = _curve == null || want.Mv <= 0 ? null : Smart.Anchor(_curve, want.Mv);
            if (!want.Manual) _lblCurve.Text = string.Format("Applied {0} MHz @ {1} mV, margin {2} MHz{3}.{4}", want.Mhz, at != null ? at.VoltageMv : want.Mv, want.Margin,
                want.Lowered.Count > 0 ? ", " + want.Lowered.Count + " point(s) lowered by hand" : "",
                _chkAuto.Checked ? " It comes back after a reboot or wake." : " It is gone after a reboot.");
            RefreshScanList();   // moves the "applied" mark
            return true;
        }

        /// <summary>The editor: every curve point under the applied curve's anchor, what the lab curve gives it, and the
        /// user's own (lower) clock. Works on the applied curve with its own margin; Apply writes it like the main Apply.</summary>
        private void ShowPointEditor()
        {
            bool debugShot = Array.IndexOf(Environment.GetCommandLineArgs(), "--openpoints") > 0;
            if (_curve == null) { if (!debugShot) MessageBox.Show(this, "The curve of this GPU could not be read, so there is nothing to edit.", "Edit points"); return; }
            if (!debugShot && (Blocked() || (_scan != null && _scan.Running) || _phaseIdx >= 0)) return;   // not during a scan or a profile (it measures the stock curve)
            SavedCurve applied = AppliedLabCurve();
            // the debug picture also works with nothing applied: it shows the curve in the boxes (and never applies)
            if (applied == null && debugShot) applied = CurveStore.Load().WithFlat((int)_numMv.Value, (int)_numMhz.Value, _margin, null);
            if (applied == null)
            {
                MessageBox.Show(this, "Apply a curve first (the flat-curve Apply or one of the recommendations). The editor then lets you pull single points of it down.", "Edit points");
                return;
            }
            CurvePoint anchor = Smart.Anchor(_curve, applied.Mv);
            if (anchor == null) return;
            Dictionary<int, int> auto = Smart.Flatten(_curve, applied.Mv, applied.Mhz, _plan, applied.Margin);
            var edits = new SortedDictionary<int, int>();
            foreach (KeyValuePair<int, int> e in applied.Lowered) if (e.Key < anchor.VoltageMv) edits[e.Key] = e.Value;
            List<CurvePoint> rows = _curve.Where(p => p.VoltageMv < anchor.VoltageMv).OrderByDescending(p => p.VoltageMv).ToList();   // anchor end first
            Func<CurvePoint, int> autoAt = p => p.BaseMhz + auto[p.Slot];

            using (var f = new Form
            {
                Text = "Edit points — " + LabPaths.AppName, BackColor = Bg, ForeColor = Txt, Font = Font, Icon = Icon,
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedSingle, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, ClientSize = new Size(620, 600)
            })
            {
                f.HandleCreated += delegate { try { int on = 1; DwmSetWindowAttribute(f.Handle, 20, ref on, 4); } catch { } };
                // Scaled once, with everything in it (ResumeLayout below): set in the initializer, WinForms scaled the empty window.
                f.SuspendLayout(); f.AutoScaleDimensions = UiScale.Dims; f.AutoScaleMode = AutoScaleMode.Dpi;
                int pad = 16, w = 620 - 2 * pad;
                var head = new Label { Text = "EDIT POINTS", ForeColor = Dim, Font = TitleFont, Location = new Point(pad, 12), AutoSize = true };
                var how = new Label
                {
                    Text = string.Format("Applied curve: {0} MHz from {1} mV up, margin {2} MHz. Under {1} mV every point runs what the scan proved there " +
                        "(minus the margin) or its stock clock. Pull single points DOWN here, never above that, so nothing untested is added; " +
                        "a lowered point also caps the points under it. The flat clock and the margin are set in the main window.",
                        applied.Mhz, anchor.VoltageMv, applied.Margin),
                    ForeColor = Dim, Location = new Point(pad, 38), Size = new Size(w, 84)
                };
                ListView lv = List(new Point(pad, 128), new Size(w, 320), new[] { "Voltage", "Stock", "Scan proved", "Lab curve", "Yours" }, new[] { 90, 100, 110, 110, 150 });
                lv.Scrollable = true; lv.MultiSelect = false; lv.HideSelection = false;
                var sel = new Label { Text = "Select a point to lower it.", ForeColor = Txt, Location = new Point(pad, 462), AutoSize = true };
                NumericUpDown num = Num(new Point(pad + 200, 458), 1, 100000, 1); num.Increment = 15; num.Visible = false;
                var unit = new Label { Text = "MHz", ForeColor = Dim, Location = new Point(pad + 278, 462), AutoSize = true };
                Button set = Btn("Set", new Point(pad + 318, 454), 60, Accent), back = Btn("Back to lab curve", new Point(pad + 384, 454), 130, Line),
                    clear = Btn("Clear all", new Point(pad + w - 100, 548), 100, Line), apply = Btn("Apply", new Point(pad, 548), 90, Accent),
                    cancel = Btn("Cancel", new Point(pad + 96, 548), 90, Line);
                set.Visible = back.Visible = unit.Visible = false;
                var status = new Label { Text = "", ForeColor = Dim, Location = new Point(pad, 500), Size = new Size(w, 40) };
                f.Controls.AddRange(new Control[] { head, how, lv, sel, num, unit, set, back, clear, status, apply, cancel });

                Action fill = () =>
                {
                    Dictionary<int, int> eff = Smart.Flatten(_curve, applied.Mv, applied.Mhz, _plan, applied.Margin, edits);
                    int keep = lv.SelectedIndices.Count > 0 ? lv.SelectedIndices[0] : -1, top = lv.TopItem != null ? lv.TopItem.Index : 0;
                    lv.BeginUpdate(); lv.Items.Clear();
                    foreach (CurvePoint p in rows)
                    {
                        int a = autoAt(p), y = p.BaseMhz + eff[p.Slot], proven = Smart.ProvenAt(_plan, p.VoltageMv);
                        string yours = y >= a ? "—" : edits.ContainsKey(p.VoltageMv) ? y + "  (you)" : y + "  (capped above)";
                        var it = new ListViewItem(new[] { p.VoltageMv + " mV", p.BaseMhz.ToString(), proven > 0 ? proven.ToString() : "—", a.ToString(), yours });
                        it.ForeColor = y < a ? Warn : proven > 0 ? Txt : Dim;
                        lv.Items.Add(it);
                    }
                    lv.EndUpdate();
                    if (keep >= 0 && keep < lv.Items.Count) { lv.Items[keep].Selected = true; }
                    if (top > 0 && top < lv.Items.Count) lv.TopItem = lv.Items[top];
                    clear.Enabled = edits.Count > 0;
                    int n = edits.Count, capped = rows.Count(p => p.BaseMhz + eff[p.Slot] < autoAt(p));
                    status.Text = n == 0 ? "Nothing lowered: Apply writes the lab curve as it is." :
                        string.Format("{0} point(s) set by you, {1} point(s) lower than the lab curve in all. Lower clocks cost a little speed at those voltages, never stability.", n, capped);
                };
                // the box and its buttons follow the label (a long label at large text scaling would run under them)
                int num0 = 0;
                Action place = () =>
                {
                    int g = sel.Height / 2;
                    num.Left = Math.Max(num0, sel.Right + g); unit.Left = num.Right + g / 2;
                    set.Left = unit.Right + g; back.Left = set.Right + g / 2;
                };
                Func<CurvePoint> current = () => lv.SelectedIndices.Count > 0 ? rows[lv.SelectedIndices[0]] : null;
                lv.SelectedIndexChanged += delegate
                {
                    CurvePoint p = current();
                    num.Visible = set.Visible = back.Visible = unit.Visible = p != null;
                    if (p == null) { sel.Text = "Select a point to lower it."; return; }
                    int a = autoAt(p), lo = Math.Max(1, Math.Min(a, Math.Max(p.BaseMhz - 300, p.BaseMhz + (_rangeMin < 0 ? _rangeMin : -1000))));   // floor: 300 MHz under stock (it also caps every point under it)
                    SetRange(num, lo, a);
                    int v; num.Value = edits.TryGetValue(p.VoltageMv, out v) ? Math.Max(lo, Math.Min(a, v)) : a;
                    sel.Text = string.Format("{0} mV: at most {1} MHz", p.VoltageMv, a);
                    place();
                    back.Enabled = edits.ContainsKey(p.VoltageMv);
                };
                set.Click += delegate
                {
                    CurvePoint p = current(); if (p == null) return;
                    int v = (int)num.Value;
                    if (v >= autoAt(p)) edits.Remove(p.VoltageMv); else edits[p.VoltageMv] = v;
                    fill(); back.Enabled = edits.ContainsKey(p.VoltageMv);
                };
                back.Click += delegate { CurvePoint p = current(); if (p == null) return; edits.Remove(p.VoltageMv); fill(); back.Enabled = false; num.Value = num.Maximum; };
                clear.Click += delegate { edits.Clear(); fill(); back.Enabled = false; if (num.Visible) num.Value = num.Maximum; };
                cancel.Click += delegate { f.Close(); };
                f.CancelButton = cancel;   // Esc closes it (audit F-23)
                apply.Click += delegate
                {
                    if (debugShot) { f.Close(); return; }
                    if ((_scan != null && _scan.Running) || _phaseIdx >= 0) return;
                    if (MessageBox.Show(f, string.Format("Apply {0} MHz from {1} mV up (margin {2} MHz) with {3}?\n\nLowered points only run slower than the lab curve, never faster. Reset to stock in the main window undoes it.",
                            applied.Mhz, anchor.VoltageMv, applied.Margin, edits.Count == 0 ? "no point lowered by hand" : edits.Count + " point(s) lowered by hand"),
                            "Edit points", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                    if (ApplyCurve(applied.WithFlat(applied.Mv, applied.Mhz, applied.Margin, edits), f)) f.Close();
                };
                f.Load += delegate
                {
                    // WinForms scales the size of a label twice when the label has no font of its own
                    how.Size = new Size(UiScale.S(w), lv.Top - how.Top - UiScale.S(4)); status.Size = new Size(UiScale.S(w), apply.Top - status.Top - UiScale.S(4));
                    UiScale.KeepOnScreen(f);
                };
                f.Shown += delegate
                {
                    // columns over the scaled width (AutoScale moves and sizes the controls, not the column widths)
                    // (ClientSize already leaves out the scroll bar; the last column takes the rest, or the header shows a white gap)
                    int[] share = { 13, 13, 20, 17 }; int cw = lv.ClientSize.Width, used = 0;   // "Yours" gets the rest (37 %): "2565  (capped above)" fits at 125 % (audit F-17)
                    for (int i = 0; i < share.Length; i++) { lv.Columns[i].Width = cw * share[i] / 100; used += lv.Columns[i].Width; }
                    lv.Columns[share.Length].Width = Math.Max(60, cw - used);
                    num0 = num.Left;   // scaled by now
                    fill();
                    if (debugShot)
                    {
                        // show the edited state too: lower the 3rd point by 60 MHz and select it (debug only, nothing is applied)
                        if (rows.Count > 3) { edits[rows[2].VoltageMv] = autoAt(rows[2]) - 60; fill(); lv.Items[2].Selected = true; }
                        var t = new Timer { Interval = 800 };
                        t.Tick += delegate
                        {
                            t.Stop();
                            try { using (var bm = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bm, new Rectangle(Point.Empty, f.Size)); bm.Save(Path.Combine(_dir, "points-shot.png")); } }
                            catch { }
                            f.Close();
                        };
                        t.Start();
                    }
                };
                f.ResumeLayout(false); f.PerformAutoScale();
                fill();
                f.ShowDialog(this);
            }
        }
    }
}
