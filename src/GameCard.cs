using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace GpuLab
{
    /// <summary>What the 3D scene's graphics card copies from the GPU it runs on: the model on its side, the number of memory chips and what is printed on them.</summary>
    internal sealed class GameCard
    {
        public string Model = "GPU CURVE LAB", Memory = "GDDR6"; public int Chips = 8, ChipGbit = 16, Gbps;

        public static GameCard Read()
        {
            var c = new GameCard();
            try
            {
                using (var nv = new Nvml())
                {
                    string name = nv.Name ?? ""; int bits, gb, mhz; nv.MemoryFacts(out bits, out gb, out mhz); string m = Short(name); if (m != "") c.Model = m;
                    c.Memory = NvCurve.MemoryType() ?? TypeByName(name); if (mhz > 0) c.Gbps = (int)Math.Round(mhz * 2 / 1000.0);
                    if (bits > 0) c.Chips = ChipCount(bits); if (gb > 0) c.ChipGbit = Density(gb, c.Chips);
                }
            }
            catch { }
            return c;
        }

        /// <summary>"NVIDIA GeForce RTX 5070 Ti Laptop GPU" = "RTX 5070 Ti".</summary>
        internal static string Short(string name) { return Regex.Replace(Regex.Replace(name, @"\b(NVIDIA|GeForce|Laptop|GPU|Mobile|with|Max-Q|Design)\b", "", RegexOptions.IgnoreCase), @"\s+", " ").Trim(); }

        /// <summary>One chip per 32 bits of the memory bus. The most the board shows is 16 (512 bits).</summary>
        internal static int ChipCount(int bits) { return Math.Max(2, Math.Min(16, bits / 32)); }

        /// <summary>Gigabits per chip. Cards with twice the memory carry a second set on the back of the board: no chip is larger than 24 Gb.</summary>
        internal static int Density(int gb, int chips) { double d = gb * 8.0 / chips; while (d > 26) d /= 2; return new[] { 4, 8, 16, 24 }.OrderBy(x => Math.Abs(x - d)).First(); }

        /// <summary>For drivers that do not say it.</summary>
        internal static string TypeByName(string name)
        {
            Match m = Regex.Match(name, @"(RTX|GTX)\s*(\d+)(\s*Ti)?", RegexOptions.IgnoreCase); if (!m.Success) return "GDDR6"; int n = int.Parse(m.Groups[2].Value), tier = n % 100; bool laptop = GlLoad.IsLaptopName(name), ti = m.Groups[3].Success;
            if (n >= 5050 && n < 6000) return "GDDR7"; if (n >= 4000 && n < 5000) return tier >= 70 && !laptop ? "GDDR6X" : "GDDR6"; if (n >= 3000 && n < 4000) return !laptop && (tier >= 80 || (tier == 70 && ti)) ? "GDDR6X" : "GDDR6";
            if (n >= 1600 && n < 3000) return n == 1650 || n == 1660 && !ti ? "GDDR5" : "GDDR6"; return n == 1080 ? "GDDR5X" : "GDDR5";
        }

        /// <summary>Where the chips sit around the GPU: x, y, and 1 = turned a quarter. Left and right fill first, as on real boards.</summary>
        internal static double[,] Places(int chips)
        {
            int[] n = chips >= 16 ? new[] { 4, 4, 4, 4 } : chips >= 12 ? new[] { 3, 3, 3, 3 } : chips >= 10 ? new[] { 3, 3, 2, 2 } : chips >= 8 ? new[] { 3, 3, 2, 0 } : chips >= 6 ? new[] { 2, 2, 2, 0 } : chips == 5 ? new[] { 2, 1, 2, 0 } : chips == 4 ? new[] { 0, 2, 2, 0 } : chips == 3 ? new[] { 0, 2, 1, 0 } : new[] { 0, 2, 0, 0 };
            var l = new List<double[]>(); const double at = 4.1, step = 1.75;
            for (int side = 0; side < 4; side++) for (int i = 0; i < n[side]; i++) { double u = ((n[side] - 1) / 2.0 - i) * step; l.Add(side < 2 ? new[] { side == 0 ? -at : at, u, 1 } : new[] { -u, side == 2 ? at : -at, 0 }); }
            var r = new double[l.Count, 3]; for (int i = 0; i < l.Count; i++) for (int k = 0; k < 3; k++) r[i, k] = l[i][k]; return r;
        }
    }
}
