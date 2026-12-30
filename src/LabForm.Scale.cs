using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// The open window follows the screen it is on: moved from a 125 % laptop to a 300 % TV, opened from the tray after the TV became
    /// the screen, or the scale changed in Windows. In place, no restart: a running scan or profile does not notice.
    /// </summary>
    internal sealed partial class LabForm
    {
        private bool _moving;   // the user drags or resizes the window: wait for the end

        private void FollowScreen()
        {
            if (_closing || _moving || _game != null || _advClient.Width == 0 || !Visible || WindowState == FormWindowState.Minimized) return;
            // Another window of the lab is open and laid out for the old scale: after it closes (CanFocus: a modal one).
            if (!CanFocus || (_memForm != null && !_memForm.IsDisposed)) return;
            Screen s = Screen.FromControl(this);
            float k = UiScale.For(s);
            if (Math.Abs(k - UiScale.K) > 0.02f * UiScale.K) Rescale(k, s.WorkingArea);
        }

        private void Rescale(float k, Rectangle area)
        {
            float was = UiScale.K, r = k / was;
            Func<int, int> x = v => (int)Math.Round(v * r);
            bool max = WindowState == FormWindowState.Maximized, upd = _updOn;
            _updOn = false; PlaceUpdCard(); _updOn = upd;   // its own window goes; ApplyView opens it again in the new size
            _fitting = true;   // FitToWindow rests until everything is scaled
            SuspendLayout();
            try
            {
                if (max) WindowState = FormWindowState.Normal;
                var mid = new Point(Left + Width / 2, Top + Height / 2);
                MinimumSize = MaximumSize = Size.Empty;
                Location = area.Location;   // inside its screen while it grows, or it would count as being on the next one
                UiScale.Set(k);

                // fonts: a control without one of its own takes its parent's
                var own = new List<Control>(); OwnFonts(this, own);
                var made = new Dictionary<Font, Font>();
                Func<Font, Font> font = f => { Font n; if (!made.TryGetValue(f, out n)) made[f] = n = UiScale.Again(f, was); return n; };
                ChartFont = font(ChartFont); ChartBold = font(ChartBold); HeaderFont = font(HeaderFont); TitleFont = font(TitleFont);
                SFont = font(SFont); SBold = font(SBold); SStep = font(SStep); STitle = font(STitle); SValue = font(SValue); STile = font(STile);
                if (_scanFont != null) _scanFont = font(_scanFont);
                var fonts = own.Select(c => font(c.Font)).ToList();
                Font = font(Font);
                foreach (Control c in Controls) c.Scale(new SizeF(r, r));
                for (int i = 0; i < own.Count; i++) own[i].Font = fonts[i];
                _updText.Size = new Size(UiScale.S(332), UiScale.S(34)); _updClose.Size = new Size(UiScale.S(20), UiScale.S(20));

                // the designed sizes that Relayout and FitToWindow start from
                _scanTop0 = x(_scanTop0); _clientH0 = x(_clientH0); _curveH0 = x(_curveH0); _designH = x(_designH);
                _fitW0 = UiScale.S(1240); _fitH0 = x(_fitH0); _chartW0 = x(_chartW0); _chartH0 = x(_chartH0);
                _profL0 = x(_profL0); _profH0 = x(_profH0); _curveTop0 = x(_curveTop0); _scanW0 = x(_scanW0); _scanH0 = x(_scanH0); _lvW0 = x(_lvW0); _lvH0 = x(_lvH0);
                _bottomGap0 = x(_bottomGap0); _scanGap0 = x(_scanGap0); _viewL0 = x(_viewL0); _updDx0 = x(_updDx0); _updTop0 = x(_updTop0);
                _scanMin = x(_scanMin); _topLossMax = x(_topLossMax); _topLoss = x(_topLoss); _scanTopNow = x(_scanTopNow);
                _tileL0 = _tileL0.Select(x).ToArray(); _tileW0 = _tileW0.Select(x).ToArray();
                _updLoc = new Point(x(_updLoc.X), x(_updLoc.Y));
                Size frame = Size - ClientSize;
                _advMin = new Size(_fitW0 + frame.Width, x(_advMin.Height - frame.Height) + frame.Height);
                _advClient = new Size(Math.Max(_fitW0, x(_advClient.Width)), Math.Max(_fitH0, x(_advClient.Height)));   // cut at a small screen: its full height again (ApplyView cuts it where needed)
                FitColumns(_lvPhases); FitColumns(_lvScan);
                ResumeLayout(false);
                _fitting = false;
                ApplyView();
                Location = new Point(Math.Max(area.Left, Math.Min(mid.X - Width / 2, area.Right - Width)), Math.Max(area.Top, Math.Min(mid.Y - Height / 2, area.Bottom - Height)));
                if (max && _advanced) WindowState = FormWindowState.Maximized;
            }
            finally { _fitting = false; }
            Invalidate(true);
        }

        private static void OwnFonts(Control p, List<Control> to)
        {
            foreach (Control c in p.Controls)
            {
                if (!ReferenceEquals(c.Font, p.Font)) to.Add(c);
                OwnFonts(c, to);
            }
        }
    }
}
