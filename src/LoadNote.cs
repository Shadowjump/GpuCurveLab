using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace GpuLab
{
    /// <summary>What the load window of the scan and the profile says about itself: made by the lab twice a second (LabForm.Tick), drawn over the film
    /// by the window's own thread. Never changed after it was handed over.</summary>
    internal sealed class LoadNote
    {
        /// <summary>Title = what runs, Left = time left, Why = one line in plain words, Check = the errors (null = none are looked for), Last = how the step before ended.</summary>
        public string Title = "", Left = "", Why = "", Check, Last;
        /// <summary>An error: red text, and the lights of the card glow red (GameScene.Alarm).</summary>
        public bool Bad;
        public Sample Now;

        private static readonly Color Blue = Color.FromArgb(70, 200, 255), Grey = Color.FromArgb(165, 174, 188), Green = Color.FromArgb(70, 220, 120), Red = Color.FromArgb(255, 105, 110);
        private const int Wide = 620;

        /// <summary>One word for the pipe to the window's process.</summary>
        public string Pack()
        {
            Sample s = Now; return CudaHelper.Pack(string.Join("\u001f", new[] { Title, Left, Why, Check ?? "\u0001", Last ?? "\u0001", Bad ? "1" : "0", s == null ? "" : s.CoreMhz + "," + s.VoltageMv + "," + (int)Math.Round(s.PowerW) + "," + s.TempC }));
        }
        public static LoadNote Unpack(string word)
        {
            string[] f = CudaHelper.Unpack(word).Split('\u001f'), v = f[6].Split(',');
            return new LoadNote { Title = f[0], Left = f[1], Why = f[2], Check = f[3] == "\u0001" ? null : f[3], Last = f[4] == "\u0001" ? null : f[4], Bad = f[5] == "1",
                Now = v.Length < 4 ? null : new Sample { CoreMhz = int.Parse(v[0]), VoltageMv = int.Parse(v[1]), PowerW = int.Parse(v[2]), TempC = int.Parse(v[3]) } };
        }

        /// <summary>k = the screen's scale. Always the same size for one k: the window keeps one texture.</summary>
        public Bitmap Draw(float k)
        {
            var bmp = new Bitmap((int)(Wide * k), (int)(196 * k), PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; g.ScaleTransform(k, k);
                using (var back = new SolidBrush(Bad ? Color.FromArgb(220, 62, 6, 12) : Color.FromArgb(200, 8, 10, 14))) g.FillRectangle(back, 0, 0, Wide, 196); using (var b = new SolidBrush(Bad ? Red : Blue)) g.FillRectangle(b, 0, 0, 4, 196);
                float end = Wide - 14; if (Left != "") end -= Put(g, Left, 17, true, Color.White, Wide - 14, 9, 0, true) + 10;
                Put(g, Title, 17, true, Bad ? Color.White : Blue, 16, 9, end - 16);
                string[] cell = { "CLOCK", Now == null || Now.CoreMhz <= 0 ? "—" : Now.CoreMhz + " MHz", "VOLTAGE", Now == null || Now.VoltageMv <= 0 ? "—" : Now.VoltageMv + " mV",
                    "POWER", Now == null || Now.PowerW <= 0 ? "—" : Now.PowerW.ToString("F0") + " W", "TEMP", Now == null || Now.TempC <= 0 ? "—" : Now.TempC + " °C" };
                for (int i = 0; i < 4; i++) { Put(g, cell[i * 2], 12, false, Grey, 16 + i * 152, 40, 150); Put(g, cell[i * 2 + 1], 25, true, Color.White, 14 + i * 152, 53, 152); }
                if (Bad) Put(g, Check ?? "ERROR", 23, true, Red, 15, 104, Wide - 28);   // instead of the why: nothing else matters now
                else { Put(g, Why, 14, false, Color.White, 16, 96, Wide - 30); if (Check != null) Put(g, Check, 16, true, Green, 16, 124, Wide - 30); }
                if (Last != null) Put(g, Last, 14, false, Grey, 16, 156, Wide - 30);
            }
            return bmp;
        }

        /// <summary>Writes t and returns its width; room > 0: cut with "…" there.</summary>
        private static float Put(Graphics g, string t, float px, bool bold, Color c, float x, float y, float room, bool right = false)
        {
            using (var f = new Font("Segoe UI", px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel)) using (var b = new SolidBrush(c))
            using (var s = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter })
            {
                float w = g.MeasureString(t, f).Width; if (right) x -= w;
                if (room > 0) g.DrawString(t, f, b, new RectangleF(x, y, room, px * 1.6f), s); else g.DrawString(t, f, b, x, y);
                return w;
            }
        }
    }
}
