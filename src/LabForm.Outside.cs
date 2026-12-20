using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// Notices when the GPU no longer has what the lab set: another tuning tool, a driver restart or sleep took the curve or the
    /// memory offset away or changed it. Compared with gpu-live.txt (LabMark), never with gpu-curve.txt. It only tells: putting
    /// settings back by itself could bring back the very clock that crashed the driver.
    /// </summary>
    internal sealed partial class LabForm
    {
        private int _outTick, _outSeen; private string _outKey, _outSaid;
        private bool _outCard, _outOverUpdate;   // the update card shows this notice; it took the place of an update offer
        private int _updNotesW;                  // width of the card's second button before this notice widened it

        /// <summary>The lab just wrote to the GPU and leaves it like this.</summary>
        private void NoteLive() { if (_dry || _blocked != null) return; LabMark.Note(); _outSeen = 0; _outKey = null; }

        /// <summary>At start: settings that are simply gone mean the PC was restarted (the reapply task writes its own mark). Nothing to report.</summary>
        private void StartOutsideWatch()
        {
            if (_dry || _blocked != null || ScanLock.HeldElsewhere()) return;
            LabMark mark = LabMark.Load(), live = mark == null || mark.Stock ? null : LabMark.Live();
            if (live != null && live.Stock) LabMark.Note();
        }

        /// <summary>Every live tick (0.5 s); looks at the GPU every 5 s and speaks after three equal looks in a row, or a minute when
        /// the curve is simply gone and the wake reapply may be about to bring it back.</summary>
        private void WatchOutside()
        {
            if (_dry || _blocked != null || ++_outTick % 10 != 0) return;
            if (LabBusy || MemScanRunning || _updWorking || _memRestore != null || _memRestoreOffsets != null || _memRestoreMem != 0 || ScanLock.HeldElsewhere()) { _outSeen = 0; return; }
            LabMark mark = LabMark.Load(), live = mark == null ? null : LabMark.Live();
            if (live == null) return;
            string diff = mark.Differs(live);
            if (diff == null) { _outSeen = 0; _outKey = _outSaid = null; if (_outCard) HideOutside(); return; }
            string key = diff + "|" + live;
            if (key != _outKey) { _outKey = key; _outSeen = 0; }
            if (++_outSeen < (live.Core.Count == 0 && _chkAuto.Checked ? 12 : 3) || _outSaid == key) return;
            _outSaid = key;
            ReadCurve(); RefreshScanList();
            if (mark.Stock) return;   // nothing of the lab's was on: the curve line says "not by the lab", that's all
            ShowOutside(diff);
        }

        private void ShowOutside(string diff)
        {
            bool offer = _updOn && _upd != null && !_outCard || _outOverUpdate;
            ShowUpdCard(Warn, "Your GPU settings were changed", "Now: " + diff + ". Another tool, sleep or a driver restart can do that.");
            _outCard = true; _outOverUpdate = offer;
            _updGo.Text = "Apply again"; _updGo.Visible = _updGo.Enabled = true;
            if (_updNotesW == 0) _updNotesW = _updNotes.Width;
            _updNotes.Text = "Reset to stock"; _updNotes.Width = _updGo.Width * 4 / 5;
            _updNotes.Visible = _updNotes.Enabled = true; _updNotes.Left = _updGo.Right + Scale8();
            if (_updPop != null && !_updPop.IsDisposed) _updPop.Text = LabPaths.AppName;
            _tray.Note("Your GPU settings were changed", "Now: " + diff + ". Open the lab to apply them again.");
        }

        /// <summary>The card is about to show something else: its second button as it was.</summary>
        private void EndOutsideCard()
        {
            if (!_outCard) return;
            _outCard = false;
            _updNotes.Text = "What's new"; if (_updNotesW > 0) _updNotes.Width = _updNotesW;
        }

        private void HideOutside()
        {
            bool offer = _outOverUpdate; _outOverUpdate = false;
            EndOutsideCard();
            _updOn = false; PlaceUpdCard();
            if (offer && _upd != null && !_updWorking) OfferUpdate(_upd);
        }

        /// <summary>"Apply again": the same guarded Apply as the buttons, then the memory offset the lab had set.</summary>
        private void ApplyAgain()
        {
            if (LabBusy || Blocked()) return;
            LabMark mark = LabMark.Load(); SavedCurve c = CurveStore.Load();
            if (mark == null) return;
            int mem = mark.Mem; bool curve = mark.Core.Count > 0 && c.Mv > 0 && c.Mhz > 0;
            string what = (curve ? string.Format("{0} MHz @ {1} mV", c.Mhz, c.Mv) : "") + (mem != 0 ? (curve ? " + " : "") + "memory " + mem.ToString("+0;-0") + " MHz" : "");
            if (what.Length == 0) { HideOutside(); NoteLive(); return; }
            if (MessageBox.Show(this, "Set this again: " + what + "?\n\nIf a game or the driver crashed just before, these settings may be too high for your GPU: press Cancel and apply a lower one, or use a bigger safety margin." +
                    OtherTuners.Hint(), "Apply again", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            if (curve && !ApplyCurve(c.WithFlat(c.Mv, c.Mhz, c.Margin, c.Lowered), this)) return;
            int now, mn, mx, bs;
            if (mark.MemKnown && NvCurve.MemOffset(out now, out mn, out mx, out bs) && now != mem)
            {
                GuardSignal.Hold();
                SavedCurve s = CurveStore.Load(); s.Pending = true;
                string problem = !CurveStore.Save(s) ? "gpu-curve.txt could not be written (the crash guard needs it)" : NvCurve.SetMemOffset(mem) ? null : NvCurve.LastError;
                _guard.Stop(); _guard.Start();
                if (problem != null) MessageBox.Show(this, "The memory clock could not be set to " + mem.ToString("+0;-0;0") + " MHz: " + problem + ".", "Apply again");
            }
            NoteLive(); ReadCurve(); ReadMemory(); RefreshScanList();
            HideOutside();
        }
    }
}
