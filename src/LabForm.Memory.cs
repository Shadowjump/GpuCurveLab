using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// Memory overclock: a row in the curve card ("Memory overclock…" + what is applied) and its own window with the scan,
    /// the results and Apply. While that window is open the main window is disabled (like a dialog), so a core scan, a
    /// profile or an Apply can never run next to a memory scan. Minimizing it goes to the tray with the main window.
    /// </summary>
    internal sealed partial class LabForm
    {
        private Button _btnMem;
        private Label _lblMem;
        private Form _memForm;
        private MemScan _memScan;
        private MemJournal _memJournal;
        private readonly MemState _memView = new MemState();   // what the window shows when no scan runs
        private Label _memInfo, _memStatus, _memReco, _memTitle, _memHow, _memPower;
        private ListView _lvMem;
        private Button _memStart, _memStop, _memRestart, _memOptions, _memApply, _memStock;
        private MemTuning _memTune = LabSettings.LoadMemTuning();
        private int _memBase, _memMin, _memMax, _memNow, _memTick;
        private bool _memOk;

        private void BuildMemoryRow(Panel card)
        {
            _btnMem = Btn("Memory overclock (beta)…", new Point(12, 160), 140, Line);
            _btnMem.Click += delegate { OpenMemory(); };
            _lblMem = Note("", new Point(160, 164), 200, 20); _lblMem.AutoSize = true;
            card.Controls.Add(_btnMem); card.Controls.Add(_lblMem);
            ReadMemory();
        }

        /// <summary>Reads the memory offset / range now (cheap). Updates the row in the curve card.</summary>
        private void ReadMemory()
        {
            _memOk = _blocked == null && NvCurve.MemOffset(out _memNow, out _memMin, out _memMax, out _memBase);
            if (_memOk) _memBase -= _memNow;   // the driver reports the P0 clock with the offset in it
            if (_lblMem == null) return;
            string t = !_memOk ? "Memory: not adjustable on this GPU" : _memNow == 0 ? "Memory: stock" : string.Format("Memory: {0:+0;-0} MHz", _memNow);
            if (_lblMem.Text != t) _lblMem.Text = t;
            _lblMem.ForeColor = _memOk && _memNow != 0 ? Good : Dim;
            _btnMem.Enabled = _memOk || (_memJournal != null && _memJournal.HasEntries);
        }

        private bool MemScanRunning { get { return _memScan != null && _memScan.Running; } }

        /// <summary>
        /// At start: a memory scan that died mid-step (app killed, driver hang, PC crash) may have left its offset and its
        /// clock pins (core held high, memory pinned) behind. Clear them, count the step as errors, and put the applied curve
        /// and memory setting back (rewriting the curve also re-sets its clock cap, which the unpin removed).
        /// </summary>
        private void RecoverMemoryCrash()
        {
            if (_dry || _blocked != null) return;
            if (_memJournal == null) _memJournal = new MemJournal(_dir, _dry);
            if (!_memJournal.HasEntries || ScanLock.HeldElsewhere()) return;
            string crash = _memJournal.Replay(_memView, true);
            if (crash != null) ClearMemoryCrash(crash);
        }

        /// <summary>
        /// A memory scan step that never finished (found at start, or when the window opens): take away what the scan may
        /// have left (its test offset, its clock pins) and put the applied settings back. Two cases:
        /// - App killed / driver reset, no reboot: the test offset and the pins are still set; the curve is stock.
        /// - After a reboot: nothing of the scan is left, and the startup reapply may already have put the saved curve,
        ///   its clock cap and memory offset back, still inside its 60 s crash guard (Pending). Its memory offset matches
        ///   the saved one and stays; the unpin below also removes the curve's cap, so that goes back.
        /// While Pending is set no curve is written from stock here: that would get round the crash guard.
        /// </summary>
        private void ClearMemoryCrash(string crash)
        {
            Dictionary<int, int> raw = CurveOffsetsNow();   // after a reboot the reapply has already written the curve (cool: exact)
            SavedCurve saved = CurveStore.Load();
            int left, mmin, mmax, mbase;
            bool memRead = NvCurve.MemOffset(out left, out mmin, out mmax, out mbase);
            bool memKept = memRead && left == saved.MemMhz;   // the saved offset (or stock): not the scan's
            if (!memKept) NvCurve.SetMemOffset(0);
            Nvml.UnlockMemClock(); Nvml.UnlockClocks();
            bool back = false;
            if (!saved.Pending)
            {
                _memRestore = saved.HasCore ? saved : null;
                _memRestoreOffsets = saved.HasCore ? raw : null;
                _memRestoreMem = memKept ? 0 : saved.MemMhz;
                back = saved.HasCore || saved.MemMhz != 0;
                RestoreAfterMemScan();
            }
            else if (raw != null && saved.Mv > 0 && saved.Mhz > 0)
            {
                // the curve also had a GPU clock cap: the unpin above removed it
                List<CurvePoint> now = NvCurve.Read();
                string e;
                if (now != null && now.Count > 0) CurveApply.Cap(now, saved.Mv, saved.Mhz, NeedsCap(now, saved.Mhz), out e);
            }
            LabMark.Note();
            ReadCurve(); ReadMemory();
            _lblCurve.Text = crash + (back ? " Your applied settings were put back." : "");
            SimpleNotice(_lblCurve.Text);   // Simple view has no curve card: say it in a box
        }

        /// <summary>Called by the main timer (every 0.5 s): refresh the row now and then, and the window while it is open.</summary>
        private void MemoryTick()
        {
            if (++_memTick % 6 == 0 && !MemScanRunning) ReadMemory();
            if (_memForm != null && !_memForm.IsDisposed && _memForm.Visible) RefreshMemoryWindow();
        }

        private void OpenMemory()
        {
            if (_memForm != null && !_memForm.IsDisposed) { _memForm.Show(); _memForm.Activate(); return; }
            if (Blocked()) return;
            if (LabBusy) { MessageBox.Show(this, "Wait until the profile, scan or load test has finished.", "Memory overclock"); return; }
            if (_memJournal == null) _memJournal = new MemJournal(_dir, _dry);
            _memView.CapMhz = _memTune.MaxMhz;
            string crash = _memJournal.Replay(_memView, !ScanLock.HeldElsewhere());
            if (crash != null && !_dry) ClearMemoryCrash(crash);   // the crash may have left the offset that crashed, and the test's clock pins
            ReadMemory();

            var f = _memForm = new Form
            {
                Text = "Memory overclock (beta) — " + LabPaths.AppName, BackColor = Bg, ForeColor = Txt, Font = Font, Icon = Icon,
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedSingle, MaximizeBox = false, MinimizeBox = true,
                ShowInTaskbar = false,
                ClientSize = new Size(860, 600)
            };
            f.HandleCreated += delegate { try { int on = 1; DwmSetWindowAttribute(f.Handle, 20, ref on, 4); } catch { } };
            // Scaled once, with everything in it (ResumeLayout below): set in the initializer, WinForms scaled the empty window.
            f.SuspendLayout(); f.AutoScaleDimensions = UiScale.Dims; f.AutoScaleMode = AutoScaleMode.Dpi;
            int pad = 16, w = 860 - 2 * pad;   // 96-dpi layout; MemLayout fits it after scaling
            _memTitle = new Label { Text = "MEMORY OVERCLOCK · BETA", ForeColor = Dim, Font = TitleFont, Location = new Point(pad, 12), AutoSize = true };
            _memInfo = new Label { ForeColor = Txt, Location = new Point(pad, 38), Size = new Size(w, 22) };
            _memHow = new Label
            {
                ForeColor = Dim, Location = new Point(pad, 62), Size = new Size(w, 70),
                Text = "Beta feature for now: it has been tested on few GPUs, so check your games after applying it and report problems on GitHub. " +
                       "Raises the video-memory clock step by step. Each step fills most of the video memory with test data, checks every " +
                       "bit of it and measures the memory's real speed; the best one then has to pass a long confirm run. Too high a clock shows up as wrong data first (the " +
                       "artifacts you may see before a freeze) and, on GDDR6X / GDDR7, as lost speed: the memory repeats bad transfers. " +
                       "So the best setting is where the speed stops rising, not the highest clock that doesn't crash. The test can't play a " +
                       "video or a game for you: if you see artifacts there, use a lower offset."
            };
            _memStart = Btn("Start memory scan", new Point(pad, 138), 150, Accent); _memStart.Click += delegate { StartMemScan(); };
            _memStop = Btn("Stop", new Point(pad + 160, 138), 70, Line); _memStop.Click += delegate { if (_memScan != null) { _memScan.Stop(); _memStatus.Text = "Stopping…"; } };
            _memRestart = Btn("Start over", new Point(pad + 240, 138), 100, Line);
            _memRestart.Click += delegate
            {
                if (MemScanRunning || !_memJournal.HasEntries) return;
                if (MessageBox.Show(f, "Forget all memory scan results and start from scratch?", "Memory overclock", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                _memJournal.Write("RESET", 0, 0, "start over"); _memJournal.Replay(_memView, false); RefreshMemoryWindow();
            };
            _memOptions = Btn("Options…", new Point(pad + 350, 138), 90, Line); _memOptions.Click += delegate { ShowMemOptions(); };
            _memStatus = new Label { ForeColor = Dim, Location = new Point(pad, 176), Size = new Size(w, 40) };
            _lvMem = List(new Point(pad, 220), new Size(w, 230), new[] { "Offset", "Memory clock", "Speed", "vs stock", "Power", "Checked", "Result" }, new[] { 90, 105, 80, 75, 95, 95, 280 });
            _lvMem.ShowItemToolTips = true; _lvMem.Scrollable = true; _lvMem.MultiSelect = false; _lvMem.HideSelection = false;
            // A passed row at or under the confirmed best can be chosen instead of the scan's pick (e.g. the pick looks fine
            // in the scan but not in a game): Apply then sets that one. Click it again / elsewhere to go back to the pick.
            _lvMem.SelectedIndexChanged += delegate
            {
                if (_memFilling) return;
                _memChosen = _lvMem.SelectedItems.Count == 1 && _lvMem.SelectedItems[0].Tag is int ? (int)_lvMem.SelectedItems[0].Tag : 0;
                RefreshMemoryWindow();
            };
            _memReco = new Label { ForeColor = Txt, Location = new Point(pad, 460), Size = new Size(w, 62) };
            _memApply = Btn("Apply", new Point(pad, 520), 150, Accent); _memApply.Click += delegate { ApplyMemoryPick(); };
            _memStock = Btn("Memory to stock", new Point(pad + 160, 520), 140, Line); _memStock.Click += delegate { MemoryToStock(true); };
            _memPower = new Label
            {
                ForeColor = Dim, Location = new Point(pad, 558), Size = new Size(w, 36),
                Text = "Check your games before and after (FPS, artifacts). Reset to stock in the main window also puts the memory back."
            };
            f.Controls.AddRange(new Control[] { _memTitle, _memInfo, _memHow, _memStart, _memStop, _memRestart, _memOptions, _memStatus, _lvMem, _memReco, _memApply, _memStock, _memPower });
            f.Load += delegate
            {
                foreach (ColumnHeader c in _lvMem.Columns) c.Width = UiScale.S(c.Width);   // WinForms scales the list, not its columns
                MemLayout();
            };

            // While this window is open the main window's actions bring it forward instead of running (Blocked); the main
            // window itself stays live (tiles, chart).
            f.FormClosing += (s, e) =>
            {
                if (!MemScanRunning) return;
                // closing the main window (or Exit in the tray) closes this one first: stop without asking, progress is kept
                if (e.CloseReason == CloseReason.FormOwnerClosing) { _memScan.Stop(); _memScan.Join(15000); return; }
                if (MessageBox.Show(f, "Stop the memory scan? Progress is kept: Continue memory scan picks up from there.", "Memory overclock", MessageBoxButtons.OKCancel) != DialogResult.OK) { e.Cancel = true; return; }
                _memScan.Stop(); _memScan.Join(15000);
            };
            f.FormClosed += delegate { _memForm = null; ReadMemory(); Activate(); };
            f.Resize += delegate
            {
                // minimize = both windows to the tray; the tray icon brings both back
                if (f.WindowState != FormWindowState.Minimized) return;
                f.Hide(); f.WindowState = FormWindowState.Normal;
                WindowState = FormWindowState.Minimized;
            };
            f.ResumeLayout(false); f.PerformAutoScale();
            RefreshMemoryWindow();
            f.Show(this);
        }

        /// <summary>Stacks the memory window's parts with measured text heights (after DPI scaling), and sizes the window to them.</summary>
        private void MemLayout()
        {
            Form f = _memForm;
            if (f == null || f.IsDisposed) return;
            int pad = _memTitle.Left, gap = pad / 2, w = f.ClientSize.Width - 2 * pad;
            Func<Label, int, int> fit = (l, minLines) =>
            {
                int h = TextRenderer.MeasureText(l.Text.Length == 0 ? " " : l.Text, l.Font, new Size(w, int.MaxValue), TextFormatFlags.WordBreak).Height;
                return Math.Max(h, l.Font.Height * minLines) + 2;
            };
            int y = _memTitle.Bottom + gap;
            foreach (Label l in new[] { _memInfo, _memHow }) { l.SetBounds(pad, y, w, fit(l, 1)); y = l.Bottom + gap; }
            int x = pad;
            foreach (Button b in new[] { _memStart, _memStop, _memRestart, _memOptions })
            {
                b.Width = TextRenderer.MeasureText(b.Text, b.Font).Width + b.Height;
                b.Left = x; b.Top = y; x = b.Right + gap;
            }
            y = _memStart.Bottom + gap;
            _memStatus.SetBounds(pad, y, w, _memStatus.Font.Height * 2 + 2); y = _memStatus.Bottom + gap / 2;
            _lvMem.SetBounds(pad, y, w, _lvMem.Height); y = _lvMem.Bottom + gap;
            FitMemColumns();
            _memReco.SetBounds(pad, y, w, fit(_memReco, 3)); y = _memReco.Bottom + gap;
            x = pad;
            foreach (Button b in new[] { _memApply, _memStock })
            {
                b.Width = TextRenderer.MeasureText(b.Text, b.Font).Width + b.Height;
                b.Left = x; b.Top = y; x = b.Right + gap;
            }
            y = _memApply.Bottom + gap;
            _memPower.SetBounds(pad, y, w, fit(_memPower, 1)); y = _memPower.Bottom + pad;
            // taller than the screen: the list gives up rows (it scrolls), down to four
            int over = y - (UiScale.Area(f).Height - (f.Height - f.ClientSize.Height)), least = _lvMem.Font.Height * 7;
            if (over > 0 && _lvMem.Height > least) { _lvMem.Height = Math.Max(least, _lvMem.Height - over); MemLayout(); return; }
            if (f.ClientSize.Height != y) f.ClientSize = new Size(f.ClientSize.Width, y);
            if (f.Bottom > UiScale.Area(f).Bottom || f.Top < UiScale.Area(f).Top) UiScale.KeepOnScreen(f);
        }

        /// <summary>The last column takes the rest of the list's width (inside the scroll bar, once there is one): no sideways
        /// scrolling, and no unpainted header piece at the right.</summary>
        private void FitMemColumns()
        {
            // the offset column fits its widest entry ("+3000 MHz" was cut to "+3000 M…" at 90 px); the last one takes the rest
            int wOff = TextRenderer.MeasureText("Offset", _lvMem.Font).Width + UiScale.S(16);
            foreach (ListViewItem it in _lvMem.Items) wOff = Math.Max(wOff, TextRenderer.MeasureText(it.Text, _lvMem.Font).Width + UiScale.S(16));
            if (_lvMem.Columns[0].Width < wOff) _lvMem.Columns[0].Width = wOff;
            int cols = 0; for (int i = 0; i < _lvMem.Columns.Count - 1; i++) cols += _lvMem.Columns[i].Width;
            bool vbar = _lvMem.Items.Count * (_lvMem.Font.Height + 6) > _lvMem.ClientSize.Height - _lvMem.Font.Height - 8;
            int wLast = Math.Max(60, _lvMem.Width - 4 - cols - (vbar ? SystemInformation.VerticalScrollBarWidth : 0));
            if (_lvMem.Columns[_lvMem.Columns.Count - 1].Width != wLast) _lvMem.Columns[_lvMem.Columns.Count - 1].Width = wLast;
        }

        private void RefreshMemoryWindow()
        {
            if (_memForm == null || _memForm.IsDisposed) return;
            bool running = MemScanRunning;
            MemState st = running ? _memScan.State : _memView;
            _memInfo.Text = !_memOk ? "This GPU does not allow memory overclocking (" + NvCurve.LastError + ")."
                : string.Format("Memory at full speed: {0} MHz. This GPU allows {1:+0;-0} to {2:+0;-0} MHz. Now: {3}.", _memBase, _memMin, _memMax,
                                _memNow == 0 ? "stock" : _memNow.ToString("+0;-0") + " MHz");
            string startText = running ? "Scanning…" : st.BaseGbps > 0 && !st.Done ? "Continue memory scan" : st.Done ? "Scan again" : "Start memory scan";
            bool relayout = false;
            if (_memStart.Text != startText) { _memStart.Text = startText; relayout = true; }
            _memStart.Enabled = !running && _memOk; _memStop.Enabled = running; _memRestart.Enabled = !running && _memJournal.HasEntries; _memOptions.Enabled = !running;
            if (running)
            {
                int left = Math.Max(0, (int)(_memScan.StepEnds - Mono.Now).TotalSeconds);
                string step = _memScan.Step;
                if (step != "")
                {
                    _memStatus.ForeColor = Txt;
                    _memStatus.Text = string.Format("{0} · {1:F0} GB/s{2} · {5} · {3} s left{4}",
                        step == "BASE" ? "Measuring stock speed" : (step == "CONFIRM" ? "Confirming " : step == "REF" ? "Measuring again " : "Testing ") + _memScan.StepMhz.ToString("+0") + " MHz",
                        _memScan.LiveGbps, (_memScan.LiveMemMhz > 0 ? " · memory " + _memScan.LiveMemMhz + " MHz" + (step != "BASE" && _memScan.LiveMemMhz < _memBase + _memScan.StepMhz - 25 ? " (asked " + (_memBase + _memScan.StepMhz) + ")" : "") : "") + (_memScan.LiveMemC > 0 ? " " + _memScan.LiveMemC + " °C" : ""),
                        left, _dry ? " · DRY RUN" : "",
                        _memScan.LiveChecks > 0 ? string.Format("{0} check{1} of {2:0.0} GB, no errors so far", _memScan.LiveChecks, _memScan.LiveChecks == 1 ? "" : "s", _memScan.LiveVramMb / 1024.0) : "no errors so far");
                }
            }
            else if (_memStatus.ForeColor == Txt) _memStatus.ForeColor = Dim;

            // rows: stock first, then every tested offset
            var rows = new List<ListViewItem>();
            lock (st)
            {
                double w0; st.Watts.TryGetValue(0, out w0);
                if (st.BaseGbps > 0) rows.Add(MemRow(0, st.BaseGbps, st.BaseGbps, w0, 0, null, "stock", Dim));
                foreach (var kv in st.Result)
                {
                    double g, w; st.Gbps.TryGetValue(kv.Key, out g); st.Watts.TryGetValue(kv.Key, out w);
                    MemDetail d; st.Detail.TryGetValue(kv.Key, out d);
                    bool conf = kv.Key == st.ConfirmedMhz;
                    string len = d != null && d.Seconds > 0 ? " " + MemScan.Duration(d.Seconds) : "";
                    // "passed" alone read as "stable": a short test only lets the climb go on (issue 3)
                    string r = kv.Value == "pass" ? (conf ? "confirmed" + (len != "" ? len : " " + MemScan.Duration(MemScan.ConfirmFor(_dry))) : "short test passed" + (len != "" ? " (" + len.Trim() + ")" : ""))
                             : kv.Value == "errors" ? "ERRORS: " + (d != null && d.Why != null ? d.Why : "unstable") : kv.Value == "slower" ? "slower: memory repeating bad transfers" : "not reached (driver / power)";
                    // green only at or under a confirmed clock
                    ListViewItem row = MemRow(kv.Key, g, st.BaseGbps, w, w0, d, r, kv.Value == "pass" ? (kv.Key <= st.ConfirmedMhz ? Good : Warn) : kv.Value == "errors" ? Accent : Dim);
                    if (d != null) row.ToolTipText = (d.Why != null ? d.Why + ". " : "") + d.Text();
                    rows.Add(row);
                }
                if (running && st.SuspectMhz > 0 && !st.Result.ContainsKey(st.SuspectMhz))
                    rows.Add(MemRow(st.SuspectMhz, 0, st.BaseGbps, 0, 0, null, "read slower, measuring again…", Txt));
                else if (running && st.Pending != null && st.Pending != "BASE" && !st.Result.ContainsKey(st.PendingMhz))
                    rows.Add(MemRow(st.PendingMhz, 0, st.BaseGbps, 0, 0, null, st.Pending == "CONFIRM" ? "confirming…" : "testing…", Txt));
            }
            string sig = string.Join("|", rows.Select(r => string.Join(",", r.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(x => x.Text).ToArray())).ToArray());
            if ((string)_lvMem.Tag != sig)
            {
                _lvMem.Tag = sig;
                _memFilling = true;
                try
                {
                    _lvMem.BeginUpdate(); _lvMem.Items.Clear(); _lvMem.Items.AddRange(rows.ToArray());
                    foreach (ListViewItem it in _lvMem.Items) if (_memChosen > 0 && it.Tag is int && (int)it.Tag == _memChosen) it.Selected = true;
                    _lvMem.EndUpdate();
                }
                finally { _memFilling = false; }
                FitMemColumns();
                if (running && _lvMem.Items.Count > 0) _lvMem.EnsureVisible(_lvMem.Items.Count - 1);   // follow the step under test
            }

            int pick = MemPick(st, _memChosen);
            bool chosen = pick > 0 && pick == _memChosen;
            int best; bool confirmed;
            lock (st) { best = st.Best(); confirmed = st.Confirmed(); }
            string confTime = MemConfirmTime(st);
            string reco;
            if (st.BaseGbps <= 0) reco = "Takes about 10–25 minutes. Memory errors from too high a clock can crash the driver (black screen for a few seconds) or, rarely, freeze the PC: progress is saved before every step, so just open the app again and Continue.";
            else if (running) reco = best > 0 ? string.Format("Highest useful offset so far: {0:+0} MHz{1}.", best, confirmed ? ", confirmed" : " (short test only, not confirmed yet)") : "";
            else if (best <= 0) reco = st.Done ? "Faster memory gave no extra speed on this GPU (or failed): keep it at stock." : "";
            else if (!confirmed)
                reco = string.Format("Not confirmed yet: {0:+0} MHz only passed a short test, which does not prove it is stable, so it can't be applied.\nPress {1}: the scan looks for the limit, then runs the best offset for {2}. Until that passes, keep the memory at stock.",
                    best, _memStart.Text, MemScan.Duration(_dry ? MemScan.DryConfirmSeconds : _memTune.ConfirmSeconds));
            else if (pick <= 0) reco = string.Format("Best: {0:+0} MHz, too close to stock to leave a {1} MHz safety step under it: keep memory at stock.", best, _memTune.MarginMhz);   // (audit F-27)
            else
            {
                double g; lock (st) st.Gbps.TryGetValue(best, out g);
                reco = string.Format("Best: {0:+0} MHz ({1} MHz), {2:F0} GB/s, {3:+0;-0} % vs stock, confirmed for {4} without errors.\nThe pick is {5:+0} MHz: {6} MHz under it, a little headroom for a hotter GPU in games.",
                    best, _memBase + best, g, (g / st.BaseGbps - 1) * 100, confTime, MemPick(st, 0), _memTune.MarginMhz);
                if (chosen) reco += string.Format("\nChosen in the list: {0:+0} MHz (click the stock row to go back to the pick).", pick);
                else if (_memChosen > 0) reco += string.Format("\n{0:+0} MHz can't be applied: only a passed row at or under the confirmed best.", _memChosen);
                else reco += "\nOr click a passed row at or under the best to apply that one instead.";
                double wb, wp;
                lock (st) { st.Watts.TryGetValue(0, out wb); st.Watts.TryGetValue(best, out wp); }
                if (wb > 0 && wp > 0)
                    reco += string.Format("\nPower: about {0:+0;-0} W for the faster memory. In a game the GPU shares one power limit: if \"Limited by\" says power, those watts come off the core clock; with an undervolt that keeps it under the limit, they cost nothing.", wp - wb);
            }
            if (_memChosen > 0)
            {
                // the row the user clicked: what its test really did
                MemDetail cd; lock (st) st.Detail.TryGetValue(_memChosen, out cd);
                string did = cd == null ? "" : cd.Text();
                if (did != "") reco += (reco == "" ? "" : "\n") + string.Format("{0:+0} MHz: {1}.", _memChosen, did);
            }
            if (_memReco.Text != reco) { _memReco.Text = reco; relayout = true; }
            string applyText = pick > 0 ? string.Format("Apply {0:+0} MHz", pick) : "Apply";
            if (_memApply.Text != applyText) { _memApply.Text = applyText; relayout = true; }
            _memApply.Enabled = !running && pick > 0 && _memOk;
            _memStock.Enabled = !running && _memOk && _memNow != 0;
            if (relayout && _memForm.IsHandleCreated) MemLayout();
        }

        private ListViewItem MemRow(int mhz, double g, double baseG, double w, double baseW, MemDetail d, string result, Color c)
        {
            var it = new ListViewItem(mhz == 0 ? "stock" : mhz.ToString("+0") + " MHz") { ForeColor = c, Tag = mhz };
            it.SubItems.Add((_memBase + mhz) + " MHz");
            it.SubItems.Add(g > 0 ? g.ToString("F0") + " GB/s" : "—");
            it.SubItems.Add(g > 0 && baseG > 0 && mhz != 0 ? ((g / baseG - 1) * 100).ToString("+0.0;-0.0") + " %" : "—");
            // board power with the core held at one clock, so the change from stock is what the faster memory costs
            it.SubItems.Add(w <= 0 ? "—" : mhz != 0 && baseW > 0 ? w.ToString("F0") + " W (" + (w - baseW).ToString("+0;-0") + ")" : w.ToString("F0") + " W");
            it.SubItems.Add(d != null && d.Checks > 0 ? d.Checks + " × " + (d.VramMb / 1024.0).ToString("0.0") + " GB" : "—");
            it.SubItems.Add(result);
            return it;
        }

        /// <summary>What Apply sets: the confirmed sweet spot, one fine step under it; or chosen, when the user picked a
        /// passed row at or under the confirmed best (a lower clock than a confirmed one). 0 = nothing worth applying.</summary>
        private int MemPick(MemState st, int chosen) { lock (st) return st.Pick(chosen, _memTune.MarginMhz); }

        /// <summary>How long the confirmed offset really ran ("5 min"); journals before 0.3.8 don't say: it was 5 min.</summary>
        private string MemConfirmTime(MemState st)
        {
            MemDetail d; lock (st) st.Detail.TryGetValue(st.ConfirmedMhz, out d);
            return MemScan.Duration(d != null && d.Seconds > 0 ? d.Seconds : MemScan.ConfirmFor(_dry));
        }

        private void ShowMemOptions()
        {
            if (MemScanRunning) return;
            MemTuning t = _memTune, def = new MemTuning();
            int top = _memMax > 0 ? _memMax : 6000;
            var rows = new[]
            {
                new OptionRow("First offset tested", "MHz", 25, 1000, 25, t.StartMhz, def.StartMhz, "This first jump can be bigger than the climbing step: raise it only to a clock you already know is fine."),
                new OptionRow("Highest offset tested", "MHz", 25, top, 25, t.MaxMhz > 0 ? t.MaxMhz : top, top, "The scan never goes above it. " + top + " is this driver's own limit."),
                new OptionRow("Step while climbing", "MHz", 50, 200, 25, t.CoarseMhz, def.CoarseMhz, null),
                new OptionRow("Smallest step near the limit", "MHz", 25, 50, 25, t.FineMhz, def.FineMhz, null),
                new OptionRow("Safety step under the best", "MHz", 50, 300, 25, t.MarginMhz, def.MarginMhz, "What Apply sets sits this far under the confirmed offset. Raise it if you see artifacts."),
                new OptionRow("Test while climbing", "s", 30, 300, 10, t.CoarseSeconds, def.CoarseSeconds, null),
                new OptionRow("Test near the limit", "s", 60, 600, 10, t.StepSeconds, def.StepSeconds, null),
                new OptionRow("Final confirm run", "s", 300, 3600, 60, t.ConfirmSeconds, def.ConfirmSeconds, "Longer tests find more, above all on a hot GPU."),
            };
            if (!ShowOptions(_memForm, "Memory scan options", "Results you already have are kept. Steps can only be made smaller and tests longer than the defaults: big jumps can freeze the PC and short tests miss errors.", rows)) return;
            _memTune = new MemTuning { StartMhz = rows[0].Value, MaxMhz = rows[1].Value >= top ? 0 : rows[1].Value, CoarseMhz = rows[2].Value, FineMhz = rows[3].Value,
                MarginMhz = rows[4].Value, CoarseSeconds = rows[5].Value, StepSeconds = rows[6].Value, ConfirmSeconds = rows[7].Value }.Clamp();
            LabSettings.SaveMemTuning(_memTune);
            lock (_memView) _memView.CapMhz = _memTune.MaxMhz;
            RefreshMemoryWindow();
        }

        private int _memChosen;     // offset of the row the user picked (0 = the scan's pick)
        private bool _memFilling;   // the list is being refilled: selection events are ours, not the user's

        private SavedCurve _memRestore;
        private Dictionary<int, int> _memRestoreOffsets;
        private int _memRestoreMem;

        /// <summary>The curve's offsets as the driver holds them now (slot -> MHz), or null when it is stock.</summary>
        private static Dictionary<int, int> CurveOffsetsNow()
        {
            List<CurvePoint> now = NvCurve.Read();
            if (now == null || !now.Any(p => p.OffsetMhz != 0)) return null;
            return now.ToDictionary(p => p.Slot, p => p.OffsetMhz);
        }

        /// <summary>The applied curve needs the GPU clock cap: the same test as CurveApply.Write (a point held at the
        /// driver's lowest offset still runs above the flat clock). It used to be "top > flat + 30 MHz", which left a top
        /// point 1-30 MHz over the flat clock uncapped after a memory scan (audit F-06).</summary>
        private bool NeedsCap(List<CurvePoint> curve, int mhz)
        {
            int rmin = _rangeMin, rmax;
            if (rmin == 0) NvCurve.CoreRange(out rmin, out rmax);
            return rmin < 0 && curve.Any(p => p.OffsetMhz <= rmin + 1 && p.BaseMhz + p.OffsetMhz > mhz);
        }

        /// <summary>
        /// After a memory scan (ended, stopped or the app closing): the curve and memory offset that were applied before it go
        /// back, with the same crash guard as Apply. Runs once per scan.
        /// The curve goes back as the exact offsets it had, not recomputed: the stock clocks read ~7 MHz lower on a hot GPU,
        /// so a curve recomputed right after the scan would sit a bin or two above its clock once the GPU cools.
        /// </summary>
        private void RestoreAfterMemScan()
        {
            SavedCurve c = _memRestore; Dictionary<int, int> raw = _memRestoreOffsets; int mem = _memRestoreMem;
            _memRestore = null; _memRestoreOffsets = null; _memRestoreMem = 0;
            string problem = null;
            // The scan's own "memory back to stock" at its end can fail. With no offset of the user's to put back nobody
            // looked, and the offset under test stayed on the GPU without a word (audit FB-07). Once more, then say so.
            MemScan ended = _memScan;
            if (mem == 0 && ended != null && ended.ResetProblem != null)
            {
                string why = ended.ResetProblem; ended.ResetProblem = null;
                int left, mn0, mx0, bs0;
                if (NvCurve.MemOffset(out left, out mn0, out mx0, out bs0) && left != 0 && !NvCurve.SetMemOffset(0))
                    problem = string.Format("the memory clock is still at {0:+0;-0} MHz, the offset that was being tested ({1}): press Memory to stock", left, why);
            }
            if (c == null && raw == null && mem == 0)
            {
                if (ended != null && !_dry && !_closing) LabMark.Note();
                if (problem != null && _memStatus != null && !_memStatus.IsDisposed) _memStatus.Text += " " + char.ToUpper(problem[0]) + problem.Substring(1) + ".";
                return;
            }
            GuardSignal.Hold();
            SavedCurve cur = CurveStore.Load();
            cur.Pending = true; CurveStore.Save(cur);
            if (raw != null)
            {
                List<CurvePoint> back = NvCurve.WriteOffsets(raw, true) ? NvCurve.Read() : null;
                if (back == null || back.Any(p => { int o; return raw.TryGetValue(p.Slot, out o) && Math.Abs(p.OffsetMhz - o) > 1; }))
                    problem = "your curve could not be put back (" + NvCurve.LastError + "): Apply it again";
                // the curve's GPU clock cap went with the test's clock pins
                else if (c != null && c.Mhz > 0)
                {
                    string e; if (!CurveApply.Cap(back, c.Mv, c.Mhz, NeedsCap(back, c.Mhz), out e)) problem = "your curve's clock cap could not be set again (" + e + "): Apply it again";
                }
            }
            else if (c != null && !CurveApply.Write(c, _plan, out problem)) problem = "your curve could not be put back (" + problem + "): it is stock now, Apply it again";
            if (mem != 0 && !NvCurve.SetMemOffset(mem)) problem = (problem != null ? problem + "; " : "") + "the memory offset could not be put back";
            LabMark.Note();
            if (_closing) { CurveStore.ClearPending(); GuardSignal.Release(); }   // app closing: a clean close is not a crash
            else { _guard.Stop(); _guard.Start(); }
            if (problem != null && _memStatus != null && !_memStatus.IsDisposed) _memStatus.Text += " " + char.ToUpper(problem[0]) + problem.Substring(1) + ".";
        }

        private void StartMemScan()
        {
            if (MemScanRunning || !_memOk) return;
            if (ScanLock.HeldElsewhere()) { _memStatus.Text = "Another GPU curve lab window is scanning."; return; }
            if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline)
            {
                MessageBox.Show(_memForm, "The PC is on battery: plug it in first (on battery the memory runs slower and the result would be wrong).", "Memory overclock");
                return;
            }
            bool debugStart = Array.IndexOf(Environment.GetCommandLineArgs(), "--memscan") > 0;   // debug switch: no question
            if (!_dry && !debugStart && MessageBox.Show(_memForm,
                    "Start the memory scan? It takes about 10–25 minutes with the GPU busy and the fans loud.\n\n" +
                    "Your GPU curve and memory run at stock during the scan; the curve you applied comes back when it ends or you stop it. " +
                    "Apply the memory result here afterwards.\n\n" +
                    "Too high a memory clock can crash the driver (black screen for a few seconds) or, rarely, freeze the PC. Progress is " +
                    "saved before every step: open the app again and press Continue. Close games and other GPU apps first." + OtherTuners.Hint(),
                    "Memory overclock", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            // what was applied before: put back when the scan ends (the scan itself only leaves stock behind)
            SavedCurve saved = CurveStore.Load();
            List<CurvePoint> now = _dry ? null : NvCurve.Read();
            _memRestore = !_dry && saved.HasCore && now != null && now.Any(p => p.OffsetMhz != 0) ? saved : null;
            _memRestoreOffsets = _memRestore != null ? now.ToDictionary(p => p.Slot, p => p.OffsetMhz) : null;
            _memRestoreMem = _dry ? 0 : _memNow;
            _memScan = new MemScan(_memJournal) { DryRun = _dry, CoreMaxMhz = _typicalMhz, Tuning = _memTune, CoarseSeconds = _memTune.CoarseSeconds, StepSeconds = _memTune.StepSeconds, ConfirmSeconds = _memTune.ConfirmSeconds };
            if (_dry) { _memScan.StepSeconds = MemScan.DryStepSeconds; _memScan.CoarseSeconds = MemScan.DryCoarseSeconds; _memScan.ConfirmSeconds = MemScan.DryConfirmSeconds; _memScan.BaseSeconds = MemScan.DryBaseSeconds; }
            _memScan.Status += msg => Ui(delegate { if (_memStatus != null && !_memStatus.IsDisposed) _memStatus.Text = msg; });
            _memScan.Changed += () => Ui(delegate
            {
                if (!MemScanRunning)
                {
                    _memJournal.Replay(_memView, false);
                    RestoreAfterMemScan();
                    ReadCurve(); ReadMemory();
                    _tray.Note("Memory scan ended", _memStatus != null ? _memStatus.Text : "");
                }
                RefreshMemoryWindow();
            });
            _memScan.Start();
            RefreshMemoryWindow();
        }

        private void ApplyMemoryPick()
        {
            int pick = MemPick(_memView, _memChosen);
            if (pick <= 0 || !_memOk || MemScanRunning) return;
            int conf; lock (_memView) conf = _memView.ConfirmedMhz;
            string tested = pick == conf
                ? string.Format("TESTED: the memory scan ran {0:+0} MHz for {1} without a single wrong bit. This is the confirmed clock itself, with no safety step under it.", pick, MemConfirmTime(_memView))
                : string.Format("TESTED: the memory scan ran {0:+0} MHz for {1} without a single wrong bit; this is {2} MHz under it{3}.", conf, MemConfirmTime(_memView), conf - pick,
                                pick == _memChosen ? " (your choice in the list; it passed its own shorter test too)" : "");
            if (MessageBox.Show(_memForm, string.Format("Set the memory clock to {0:+0} MHz ({1} MHz)?\n\n{2}\n\nMemory to stock (or Reset to stock in the main window) undoes it.",
                    pick, _memBase + pick, tested), "Memory overclock", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            SavedCurve c = CurveStore.Load();
            int prevMem = c.MemMhz, before = _memNow; bool prevAuto = c.Auto;
            GuardSignal.Hold();
            c.MemMhz = pick; if (c.Core == 0) c.Manual = false; c.Auto = _chkAuto.Checked; c.Pending = true;
            if (!CurveStore.Save(c)) { GuardSignal.Release(); MessageBox.Show(_memForm, "Could not write gpu-curve.txt (the crash guard needs it).\n\nNothing was changed.", "Memory overclock"); return; }   // the guard marker first: a crash right after this counts against the setting
            if (!NvCurve.SetMemOffset(pick))
            {
                string err = NvCurve.LastError;
                int now, mn, mx, bs;
                bool read = NvCurve.MemOffset(out now, out mn, out mx, out bs), same = read && now == before;
                if (read && !same)
                {
                    // The call failed but the memory clock changed (it took; the curve could not be put back and is stock).
                    // The crash guard must stay up, as the startup reapply already does (audit F-03 there, FB-07 here);
                    // the file says the new clock only if it is the tested one that was asked for.
                    if (now != pick) { c.MemMhz = prevMem; c.Auto = prevAuto; }
                    CurveStore.Save(c);
                    _guard.Stop(); _guard.Start();
                    MessageBox.Show(_memForm, string.Format("The memory clock is at {0:+0;-0} MHz now, but the driver reported a problem: {1}.\n\nLook at the curve in the main window: if it is stock, Apply it again.", now, err), "Memory overclock");
                }
                else
                {
                    c.MemMhz = prevMem; c.Auto = prevAuto; c.Pending = false; CurveStore.Save(c);   // the setting saved before stays
                    GuardSignal.Release();
                    MessageBox.Show(_memForm, "Could not set the memory clock: " + err + "." + (same ? "\n\nThe memory clock is as it was." : ""), "Memory overclock");
                }
            }
            else { _guard.Stop(); _guard.Start(); }
            LabMark.Note();
            ReadCurve(); ReadMemory(); RefreshMemoryWindow();   // the curve too: a failed put-back leaves it stock (audit F-14)
        }

        /// <summary>Memory offset back to 0, and nothing to bring back at startup. ask: confirm first.</summary>
        private void MemoryToStock(bool fromWindow)
        {
            if (!_memOk || MemScanRunning) return;
            if (!NvCurve.SetMemOffset(0)) { MessageBox.Show(fromWindow ? (IWin32Window)_memForm : this, "Could not reset the memory clock: " + NvCurve.LastError, "Memory overclock"); return; }
            SavedCurve c = CurveStore.Load();
            if (c.MemMhz != 0) { c.MemMhz = 0; if (c.Core == 0) c.Manual = false; CurveStore.Save(c); }
            LabMark.Note();
            ReadMemory(); RefreshMemoryWindow();
        }
    }
}
