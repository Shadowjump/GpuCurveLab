using System;
using System.Collections.Generic;
using System.Linq;

namespace GpuLab
{
    /// <summary>
    /// Some GPUs report a stock curve ~200 MHz too low while they rest (StockRef). Under real load the driver's answer is right, so
    /// the lab looks then: it keeps that curve, and when the applied curve came out at another clock than the one that was
    /// applied, it is written once more for the same clock and voltage. Never another setting: only the offsets change.
    /// </summary>
    internal sealed partial class LabForm
    {
        private const int OffTargetMhz = 60;       // temperature moves the clocks ~20 MHz; this is a wrong base
        private int _stockTick, _stockSeen, _stockLast, _fixes; private DateTime _fixNext = DateTime.MinValue;

        /// <summary>Every live tick; looks every 5 s, only while the GPU works hard, and acts after three equal looks in a row.</summary>
        private void WatchStock(Sample s)
        {
            if (_dry || _blocked != null || ++_stockTick % 10 != 0) return;
            bool hard = s.LoadPct >= 80 && s.PState >= 0 && s.PState <= 2 && _typicalMhz > 0 && s.CoreMhz >= _typicalMhz / 2;
            if (!hard || LabBusy || MemScanRunning || _updWorking || _memRestore != null || _memRestoreOffsets != null || _memRestoreMem != 0 || ScanLock.HeldElsewhere()) { _stockSeen = 0; return; }
            List<CurvePoint> now = NvCurve.Read();
            CurvePoint at = now == null || now.Count == 0 ? null : Smart.Anchor(now, _typicalMv);
            if (at == null) { _stockSeen = 0; return; }
            if (_stockSeen > 0 && Math.Abs(at.BaseMhz - _stockLast) > Search.FineMhz) _stockSeen = 0;   // still moving
            _stockLast = at.BaseMhz;
            if (++_stockSeen < 3) return;
            _stockSeen = 0;
            Dictionary<int, int> had = StockRef.Load(); int v;
            if (had == null || !had.TryGetValue(at.Slot, out v) || Math.Abs(v - at.BaseMhz) > 2 * Search.FineMhz) StockRef.Save(now);
            SavedCurve c = AppliedLabCurve();
            int off = c == null ? 0 : OffTarget(now, c);
            if (Math.Abs(off) <= OffTargetMhz || _fixes >= 3 || Mono.Now < _fixNext) return;
            _fixes++; _fixNext = Mono.Now.AddMinutes(10);
            if (!ApplyCurve(c.WithFlat(c.Mv, c.Mhz, c.Margin, c.Lowered), this)) return;
            string said = string.Format("Your curve ran {0} MHz {1} than you applied, because the driver had reported a wrong stock curve at rest. Corrected: {2} MHz @ {3} mV.", Math.Abs(off), off > 0 ? "faster" : "slower", c.Mhz, c.Mv);
            _lblCurve.Text = said;
            _tray.Note("GPU curve corrected", said);
        }

        /// <summary>The flat part's clock on the GPU now against the one that was applied, in MHz (+ = too fast).</summary>
        internal static int OffTarget(List<CurvePoint> now, SavedCurve c)
        {
            CurvePoint a = Smart.Anchor(now, c.Mv);
            if (a == null || a.OffsetMhz == 0) return 0;
            int off = a.FreqMhz - c.Mhz, rmin, rmax; NvCurve.CoreRange(out rmin, out rmax);
            return off < 0 && rmax > 0 && a.OffsetMhz >= rmax - 1 ? 0 : off;   // the driver allows no more: writing it again changes nothing
        }
    }
}
