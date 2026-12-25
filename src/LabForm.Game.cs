using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// The load test, a 3D scene as heavy as a game: stress test, benchmark, and stock against the applied setting (GameRun does the work, in its own window).
    /// While it runs the lab is busy (LabBusy): no Apply, scan or profile, and the live tick rests.
    /// </summary>
    internal sealed partial class LabForm
    {
        private GameRun _game; private CurveSwitch _gameSwitch; private bool _closeAfterGame;
        private Button _btnGame, _s3Stress, _s3Bench, _s3Compare;
        private string GameFile { get { return Path.Combine(_dir, "load-test.txt"); } }
        private string _gameLast;   // the newest comparison, for the line under the buttons

        /// <summary>Advanced: one button with a menu, next to the memory row.</summary>
        private void BuildGameButton(Panel card)
        {
            _btnGame = Btn("Load test…", new Point(320, 160), 90, Line);
            var menu = new ContextMenuStrip { Font = Font };
            menu.Items.Add("Stress test (until Esc)", null, delegate { StartGame(GameKind.Stress); });
            menu.Items.Add("Benchmark (about 2 minutes)", null, delegate { StartGame(GameKind.Benchmark); });
            menu.Items.Add("Compare with stock (about 5 minutes)", null, delegate { CompareWithStock(_btnGame); });
            _btnGame.Click += delegate { menu.Show(_btnGame, new Point(0, _btnGame.Height)); };
            card.Controls.Add(_btnGame);
        }

        /// <summary>Simple: three buttons on the row of "Reset to stock".</summary>
        private void BuildSimpleGame()
        {
            _s3Stress = SBtn("Stress test", Line); _s3Stress.Click += delegate { StartGame(GameKind.Stress); };
            _s3Bench = SBtn("Benchmark", Line); _s3Bench.Click += delegate { StartGame(GameKind.Benchmark); };
            _s3Compare = SBtn("Compare with stock", Line); _s3Compare.Click += delegate { CompareWithStock(_s3Compare); };
            _sCard3.Controls.AddRange(new Control[] { _s3Stress, _s3Bench, _s3Compare });
        }

        private void GameButtons()
        {
            bool on = !LabBusy && !MemScanRunning && _blocked == null;
            foreach (Button b in new[] { _btnGame, _s3Stress, _s3Bench, _s3Compare }) if (b != null && b.Enabled != on) b.Enabled = on;
        }

        /// <summary>The three results by the names the buttons use, and what is applied now.</summary>
        private List<KeyValuePair<string, SavedCurve>> GameModes(out string appliedName)
        {
            appliedName = null; var l = new List<KeyValuePair<string, SavedCurve>>(); SavedCurve on = AppliedLabCurve(), saved = CurveStore.Load();
            string[] names = { "Same speed", "Best efficiency", "Max OC" }; Smart.Pick[] picks = { Smart.SameSpeed(_plan, Usual.RefMhz, MarginMhz), Smart.BestEfficiency(_plan, MarginMhz), Smart.MaxOc(_plan, MarginMhz) };
            for (int i = 0; i < 3; i++)
            {
                if (picks[i] == null) continue; if (appliedName == null && IsApplied(picks[i], on)) appliedName = names[i];
                CurvePoint at = _curve == null ? null : Smart.Anchor(_curve, picks[i].Mv); if (at == null) continue;
                l.Add(new KeyValuePair<string, SavedCurve>(names[i], saved.WithFlat(picks[i].Mv, picks[i].Mhz, _margin, KeptLowered(saved, at.VoltageMv))));
            }
            if (on != null && appliedName == null) appliedName = "Your curve"; return l;
        }

        /// <summary>A setting is applied: that one against stock. Stock is applied: a menu of the scan's results.</summary>
        private void CompareWithStock(Control under)
        {
            if (!GameAllowed(true)) return; ReadCurve(); ReadMemory();
            string name; List<KeyValuePair<string, SavedCurve>> modes = GameModes(out name); SavedCurve on = AppliedLabCurve(); int mem = _memOk ? _memNow : 0;
            bool edited = _curve != null && _curve.Any(p => p.OffsetMhz != 0);
            if (on != null) { on.MemMhz = mem; Compare(name, on, true); return; }
            if (edited || mem != 0) { MessageBox.Show(this, edited ? "The curve on the GPU was set by another program, so the lab could not put it back after the comparison.\n\nApply one of the lab's settings first." : "Only the memory clock is changed right now.\n\nApply one of the lab's curves first; the memory setting is compared with it.", "Compare with stock"); return; }
            if (modes.Count == 0) { MessageBox.Show(this, "There is nothing to compare yet: run the scan, or apply a curve.", "Compare with stock"); return; }
            var menu = new ContextMenuStrip { Font = Font }; menu.Items.Add(new ToolStripLabel("Stock is on. Compare it with:"));
            foreach (var m in modes) { var me = m; menu.Items.Add(me.Key + "   " + me.Value.Mhz + " MHz @ " + me.Value.Mv + " mV", null, delegate { me.Value.MemMhz = 0; Compare(me.Key, me.Value, false); }); }
            menu.Show(under, new Point(0, under.Height));
        }

        private void Compare(string name, SavedCurve c, bool applied)
        {
            string what = name + " (" + c.Mhz + " MHz @ " + c.Mv + " mV" + (c.MemMhz != 0 ? ", memory " + c.MemMhz.ToString("+0;-0") + " MHz" : "") + ")";
            if (MessageBox.Show(this, "Compare stock with " + what + "?\n\nThe 3D scene runs full screen for about 5 minutes. The lab switches the GPU between the two by itself and measures each one twice. Afterwards the GPU is back on " + (applied ? "your setting" : "stock") + ".\n\nClose games first, don't use the PC meanwhile, and press Esc to stop.", "Compare with stock", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            var sw = new CurveSwitch(c, new List<ScanPoint>(_plan)); RunGame(new GameRun { Kind = GameKind.Compare, Switch = sw.To, StartsWithMode = applied, HoldSeconds = -1 }, name, sw);
        }

        private bool GameAllowed(bool measures)
        {
            if (_dry || LabBusy || MemScanRunning || Blocked()) return false;
            if (_memForm != null && !_memForm.IsDisposed) { _memForm.Activate(); return false; }   // its buttons change the memory clock
            if (measures)
            {
                int busy = 100; for (int i = 0; i < 5; i++) { try { busy = Math.Min(busy, _nvml.Read().LoadPct); } catch { busy = 0; } Thread.Sleep(120); }   // the lowest of a few: one busy moment of the desktop is nothing
                if (busy >= 15 && MessageBox.Show(this, "Another program is using the GPU right now (" + busy + " % load), so the numbers would be wrong.\n\nClose games and other 3D programs first. Measure anyway?", "Load test", MessageBoxButtons.YesNo) != DialogResult.Yes) return false;
            }
            if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline) { MessageBox.Show(this, "The PC is on battery: the GPU is held far below its normal speed. Plug it in first.", "Load test"); return false; }
            return true;
        }
        private void StartGame(GameKind kind)
        {
            if (!GameAllowed(kind != GameKind.Stress)) return; ReadCurve(); string name; GameModes(out name); RunGame(new GameRun { Kind = kind, HoldSeconds = -1 }, name ?? "Stock", null);
        }

        private void RunGame(GameRun run, string name, CurveSwitch sw)
        {
            // the scan's lock: no startup or wake reapply, and no scan from another window, while the scene measures
            using (var gate = new Mutex(false, ScanLock.Name))
            {
                bool got; try { got = gate.WaitOne(ScanLock.Wait); } catch (AbandonedMutexException) { got = true; }
                if (!got) { MessageBox.Show(this, "A scan is running in another window. Wait until it has finished.", "Load test"); return; }
                run.Mode.Name = name; run.IsSet = () => { LabMark m = LabMark.Live(); return m == null || !m.Stock; }; _game = run; _gameSwitch = sw; bool guard = _guard.Enabled; if (guard && sw != null) { _guard.Stop(); CurveStore.ClearPending(); }
                GameButtons(); SimpleTick(_last); string error = null;
                try { run.Run(_nvml); } catch (Exception ex) { error = ex.Message; }
                finally { _game = null; _gameSwitch = null; if (sw != null) sw.Finish(); gate.ReleaseMutex(); }
                if (_closing || IsDisposed) return;   // Windows is shutting down
                if (sw != null) { if (!run.Dropped) { NoteLive(); if (_outCard) HideOutside(); } ReadCurve(); ReadMemory(); RefreshScanList(); }   // dropped: the card "Your GPU settings were changed" comes by itself
                GameButtons(); if (error == null) SaveGame(run, name);
                if (run.Dropped) MessageBox.Show(this, "The GPU dropped " + (name == "Stock" ? "the memory setting" : name) + " during the test and is on stock now: its driver restarted. That setting is probably not stable on this GPU: choose one with a lower clock or more voltage.", "Load test");
                else if (run.RestoreProblem != null) MessageBox.Show(this, "After the comparison your setting could not be put back: " + run.RestoreProblem + ".\n\nPlease apply it again.", "Compare with stock");
                else if (error != null) MessageBox.Show(this, "The load test stopped: " + error + "." + (sw != null ? "\n\nThe GPU is back on what it had before." : ""), "Load test");
            }
            if (_closeAfterGame) Close(); else SimpleTick(_last);
        }

        /// <summary>One line per run in load-test.txt, newest last.</summary>
        private void SaveGame(GameRun r, string name)
        {
            string line = null; Func<GameSide, string> side = s => string.Format("{0:0.0} FPS, {1:0} W, {2:0} MHz @ {3:0} mV, {4:0} °C", s.Fps, s.Avg(x => x.PowerW), s.Avg(x => x.CoreMhz), s.Avg(x => x.VoltageMv), s.Avg(x => x.TempC));
            if (r.Kind == GameKind.Compare && r.Finished) { line = "compare · " + name + ": " + r.Verdict() + (r.Disturbed ? " (another window was in front)" : "") + " · stock " + side(r.Stock) + " · setting " + side(r.Mode); _gameLast = null; }
            else if (r.Kind == GameKind.Benchmark && r.Finished) line = "benchmark · " + name + ": " + r.Score + " points · " + side(r.Mode);
            else if (r.Kind == GameKind.Stress) line = "stress · " + name + ": " + (int)r.RanSeconds + " s, " + r.Checks + " picture checks, " + r.BadChecks + " bad · " + side(r.Mode) + (r.Finished ? "" : " · " + r.Stopped);
            if (line == null) return; try { File.AppendAllText(GameFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " · " + line + "\r\n"); } catch { }
        }
        /// <summary>"Last comparison: Best efficiency: 4 % faster, 12 W less." or nothing.</summary>
        private string LastCompare()
        {
            if (_gameLast != null) return _gameLast; _gameLast = "";
            try { string l = File.Exists(GameFile) ? File.ReadAllLines(GameFile).LastOrDefault(x => x.Contains(" · compare · ")) : null; if (l != null) { string[] p = l.Split(new[] { " · " }, StringSplitOptions.None); if (p.Length > 2) _gameLast = " Last comparison with stock, " + p[2] + "."; } } catch { }
            return _gameLast;
        }
    }
}
