using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace GpuLab
{
    /// <summary>
    /// What one curve really runs at, measured at the end of a scan with the curve on the GPU exactly as Apply writes it: "light" =
    /// the light load (a game that leaves power to spare), "heavy" = the film as the profile's full load; on laptops the error check alone (the profile's heavy phase; a demanding
    /// game on a 5070 Ti laptop sat at the same clocks). A flat curve's own clock is only a ceiling: a heavy game slides down it, and
    /// the picks did not say how far. Stock is measured the same way, so the numbers compare like with like.
    /// Lives in the scan journal (GAME lines); the newest scan result (DONE / FAIL) outdates the curves, RESET everything.
    /// </summary>
    internal sealed class GameClocks
    {
        public int LightMhz, LightMv, LightW, HeavyMhz, HeavyMv, HeavyW;

        /// <summary>pick null = the stock curve. The profile's clock is part of it: another power mode, another measurement.</summary>
        public static string Key(Smart.Pick p, int marginMhz, int usualMhz) { return Key(p == null ? 0 : p.Mv, p == null ? 0 : p.Mhz, p == null ? 0 : marginMhz, usualMhz); }
        private static string Key(int mv, int mhz, int margin, int usual) { return mv + "/" + mhz + "/" + margin + "/" + usual; }

        public string Note(Smart.Pick p, int marginMhz, int usualMhz)
        {
            return string.Format(CultureInfo.InvariantCulture, "curve {0} MHz @ {1} mV margin {2} usual {3}: light {4} MHz {5} mV {6} W, heavy {7} MHz {8} mV {9} W",
                p == null ? 0 : p.Mhz, p == null ? 0 : p.Mv, p == null ? 0 : marginMhz, usualMhz, LightMhz, LightMv, LightW, HeavyMhz, HeavyMv, HeavyW);
        }

        private static readonly Regex Line = new Regex(@"^\S+ \S+ GAME \d+ \d+ curve (\d+) MHz @ (\d+) mV margin (\d+) usual (\d+): light (\d+) MHz (\d+) mV (\d+) W, heavy (\d+) MHz (\d+) mV (\d+) W$", RegexOptions.CultureInvariant);

        public static Dictionary<string, GameClocks> Read(IEnumerable<string> lines)
        {
            var d = new Dictionary<string, GameClocks>(); var done = new Dictionary<string, string>();
            foreach (string raw in lines)
            {
                string[] f = raw.Split(' ');
                if (f.Length < 5) continue;
                if (f[2] == "RESET") { d.Clear(); done.Clear(); continue; }
                // Continue on a finished scan can write a row's old result once more (Smart.Reopen): nothing changed then
                string was; if (f[2] == "DONE" && done.TryGetValue(f[3], out was) && was == f[4]) continue;
                if (f[2] == "DONE") done[f[3]] = f[4]; else if (f[2] == "FAIL") done.Remove(f[3]);
                if (f[2] == "DONE" || f[2] == "FAIL") { foreach (string k in d.Keys.Where(k => !k.StartsWith("0/")).ToList()) d.Remove(k); continue; }
                if (f[2] != "GAME") continue;
                Match m = Line.Match(raw);
                if (!m.Success) continue;
                var v = new int[10]; bool ok = true;
                for (int i = 0; i < 10; i++) ok &= Inv.TryInt(m.Groups[i + 1].Value, out v[i]);
                if (ok && v[4] > 0 && v[7] > 0) d[Key(v[1], v[0], v[2], v[3])] = new GameClocks { LightMhz = v[4], LightMv = v[5], LightW = v[6], HeavyMhz = v[7], HeavyMv = v[8], HeavyW = v[9] };
            }
            return d;
        }

        /// <summary>The curves of these picks (null entries are skipped) and stock that have no measurement yet; null in the list = stock.</summary>
        public static List<Smart.Pick> Missing(Smart.Pick[] picks, Dictionary<string, GameClocks> have, int marginMhz, int usualMhz)
        {
            var l = new List<Smart.Pick>();
            if (picks.All(p => p == null)) return l;
            l.Add(null);
            foreach (Smart.Pick p in picks) if (p != null && !l.Any(q => q != null && q.Mv == p.Mv && q.Mhz == p.Mhz)) l.Add(p);
            l.RemoveAll(p => have.ContainsKey(Key(p, marginMhz, usualMhz)));
            return l;
        }
    }
}
