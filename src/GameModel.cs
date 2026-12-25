using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace GpuLab
{
    /// <summary>A small 3D vector (the built-in one needs a newer .NET than the lab asks for).</summary>
    internal struct V3
    {
        public double X, Y, Z;
        public V3(double x, double y, double z) { X = x; Y = y; Z = z; }
        public static V3 operator +(V3 a, V3 b) { return new V3(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
        public static V3 operator -(V3 a, V3 b) { return new V3(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static V3 operator *(V3 a, double k) { return new V3(a.X * k, a.Y * k, a.Z * k); }
        public static double Dot(V3 a, V3 b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }
        public static V3 Cross(V3 a, V3 b) { return new V3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X); }
        public V3 Unit() { double l = Math.Sqrt(Dot(this, this)); return l > 1e-12 ? this * (1 / l) : new V3(0, 0, 1); }
    }

    /// <summary>Surface kinds of the game scene; the order is the shader's material table (GameShaders.Material).</summary>
    internal enum Mat { Shroud, Pcb, Plate, Steel, Glass, Lit, Copper, Gold, Alu, Black, Led, Floor, Chip }

    /// <summary>Collects simple parts into one triangle mesh. Vertex = position, normal, material (7 floats).</summary>
    internal sealed class MeshBuilder
    {
        public readonly List<float> Verts = new List<float>();
        public readonly List<uint> Index = new List<uint>();

        private uint Vertex(V3 p, V3 n, Mat m)
        {
            Verts.Add((float)p.X); Verts.Add((float)p.Y); Verts.Add((float)p.Z); Verts.Add((float)n.X); Verts.Add((float)n.Y); Verts.Add((float)n.Z); Verts.Add((float)m);
            return (uint)(Verts.Count / 7 - 1);
        }
        /// <summary>A flat polygon.</summary>
        private void Flat(Mat m, params V3[] p)
        {
            V3 n = V3.Cross(p[1] - p[0], p[2] - p[0]).Unit(); uint a = Vertex(p[0], n, m);
            for (int i = 1; i < p.Length; i++) Vertex(p[i], n, m);
            for (uint i = 1; i + 1 < p.Length; i++) { Index.Add(a); Index.Add(a + i); Index.Add(a + i + 1); }
        }
        /// <summary>A curved sheet, rows x cols points, shaded smooth. close = the last column joins the first.</summary>
        private void Sheet(V3[,] p, Mat m, bool close)
        {
            int R = p.GetLength(0), C = p.GetLength(1); var n = new V3[R, C]; int last = close ? C : C - 1;
            for (int i = 0; i + 1 < R; i++)
                for (int j = 0; j < last; j++)
                {
                    int k = (j + 1) % C; V3 f = V3.Cross(p[i, k] - p[i, j], p[i + 1, j] - p[i, j]) + V3.Cross(p[i + 1, j] - p[i + 1, k], p[i, k] - p[i + 1, k]);
                    n[i, j] += f; n[i, k] += f; n[i + 1, j] += f; n[i + 1, k] += f;
                }
            uint a = 0;
            for (int i = 0; i < R; i++) for (int j = 0; j < C; j++) { uint v = Vertex(p[i, j], n[i, j].Unit(), m); if (i == 0 && j == 0) a = v; }
            for (int i = 0; i + 1 < R; i++)
                for (int j = 0; j < last; j++)
                {
                    uint q = a + (uint)(i * C + j), r = a + (uint)(i * C + (j + 1) % C), s = q + (uint)C, t = r + (uint)C;
                    Index.Add(q); Index.Add(r); Index.Add(s); Index.Add(r); Index.Add(t); Index.Add(s);
                }
        }

        public void Box(double x, double y, double z, double l, double w, double h, Mat m, double tx = 1, double ty = 1)
        {
            l /= 2; w /= 2; h /= 2; var v = new V3[8]; int[] sx = { -1, 1, 1, -1 }, sy = { -1, -1, 1, 1 };
            for (int i = 0; i < 4; i++) { v[i] = new V3(x + sx[i] * l, y + sy[i] * w, z - h); v[i + 4] = new V3(x + sx[i] * l * tx, y + sy[i] * w * ty, z + h); }
            Flat(m, v[3], v[2], v[1], v[0]); Flat(m, v[4], v[5], v[6], v[7]);
            for (int i = 0; i < 4; i++) { int j = (i + 1) % 4; Flat(m, v[i], v[j], v[j + 4], v[i + 4]); }
        }
        public void Rod(V3 p, V3 q, double r, Mat m, int n = 16, double r2 = -1)
        {
            if (r2 < 0) r2 = r;
            V3 d = (q - p).Unit(), u = V3.Cross(d, Math.Abs(d.Z) < 0.9 ? new V3(0, 0, 1) : new V3(1, 0, 0)).Unit(), w = V3.Cross(d, u);
            var s = new V3[2, n]; var a = new V3[n]; var b = new V3[n];
            for (int i = 0; i < n; i++) { V3 e = u * Math.Cos(2 * Math.PI * i / n) + w * Math.Sin(2 * Math.PI * i / n); s[0, i] = p + e * r; s[1, i] = q + e * r2; a[n - 1 - i] = s[0, i]; b[i] = s[1, i]; }
            Sheet(s, m, true); Flat(m, a); Flat(m, b);
        }
        /// <summary>A flat bar with round ends from (x0, y0) to (x1, y1); it can get narrower on the way.</summary>
        private void Bar(double x0, double y0, double x1, double y1, double r0, double r1, double z0, double z1, Mat m)
        {
            const int K = 12; double a = Math.Atan2(y1 - y0, x1 - x0); var low = new V3[2 * K + 2]; var top = new V3[2 * K + 2]; var side = new V3[2, 2 * K + 2]; int n = 2 * K + 2;
            for (int i = 0; i < n; i++) { bool far = i <= K; double q = a - Math.PI / 2 + Math.PI * (far ? i : i - 1) / K, r = far ? r1 : r0, x = (far ? x1 : x0) + r * Math.Cos(q), y = (far ? y1 : y0) + r * Math.Sin(q); top[i] = side[1, i] = new V3(x, y, z1); low[n - 1 - i] = side[0, i] = new V3(x, y, z0); }
            Sheet(side, m, true); Flat(m, top); Flat(m, low);
        }
        /// <summary>A screw head with a cross in it.</summary>
        private void Screw(double x, double y, double z, double r)
        {
            Rod(new V3(x, y, z), new V3(x, y, z + .05), r * 1.25, Mat.Alu, 28); Rod(new V3(x, y, z + .05), new V3(x, y, z + .16), r, Mat.Steel, 28, r * .8);
            Box(x, y, z + .157, r * 1.05, r * .26, .02, Mat.Black); Box(x, y, z + .157, r * .26, r * 1.05, .02, Mat.Black);
        }
        /// <summary>What really holds a fan: its motor plate, an arm to each side under the blades, and there a tab that lies flat on the heatsink, two screws straight down into it.
        /// dir = which way the arms go.</summary>
        private void Mount(double x, double dir)
        {
            Rod(new V3(x, 0, 3.2), new V3(x, 0, 3.6), 1.25, Mat.Black, 48);
            for (int s = 0; s < 2; s++)
            {
                double a = dir + s * Math.PI, u = Math.Cos(a), v = Math.Sin(a), R = FanR + 1.06, cx = x + R * u, cy = R * v, h = .92;
                Bar(x + .9 * u, .9 * v, cx, cy, .62, .40, 3.22, 3.42, Mat.Black);                                     // arm, wide at the motor, under the ring
                Bar(cx + h * v, cy - h * u, cx - h * v, cy + h * u, .40, .40, 3.12, 3.24, Mat.Alu);                   // the strip on the fins that takes the screws
                Bar(cx + h * v, cy - h * u, cx - h * v, cy + h * u, .33, .33, 3.24, 3.46, Mat.Black);                 // the tab
                for (int e = -1; e <= 1; e += 2) Screw(cx - e * h * v, cy + e * h * u, 3.46, .19);
            }
            for (int w = -1; w <= 1; w++)                                       // the fan's wires, laid along the arm and down between the fins
            {
                double u = Math.Cos(dir), v = Math.Sin(dir), o = w * .13; Func<double, double, V3> P = (r, z) => new V3(x + r * u - o * v, r * v + o * u, z);
                Pipe(new List<V3> { P(1.1, 3.47), P(2, 3.47), P(3, 3.47), P(4, 3.47), P(FanR + .3, 3.46) }, .055, w == 0 ? Mat.Copper : Mat.Shroud, 10, new V3(-v, u, 0));
            }
        }
        public void Pipe(IList<V3> c, double r, Mat m, int n, V3 side)
        {
            var s = new V3[c.Count, n];
            for (int i = 0; i < c.Count; i++)
            {
                V3 t = (c[Math.Min(i + 1, c.Count - 1)] - c[Math.Max(i - 1, 0)]).Unit(), u = V3.Cross(t, side).Unit(), w = V3.Cross(t, u);
                for (int k = 0; k < n; k++) s[i, k] = c[i] + u * (r * Math.Cos(2 * Math.PI * k / n)) + w * (r * Math.Sin(2 * Math.PI * k / n));
            }
            Sheet(s, m, true);
        }

        // ----- the graphics card: x = length (30), y = height (12), z = thickness, fans look up -----
        public static readonly double[] Fans = { -9.6, 0, 9.6 };
        public const double FanR = 4.35;

        /// <summary>The GPU this card copies (GameScene sets it before it builds anything).</summary>
        public static GameCard Card = new GameCard();
        /// <summary>Where its memory chips sit. GameBoard prints their names at the same places.</summary>
        public static double[,] Memory { get { return GameCard.Places(Card.Chips); } }
        private static readonly double[] Plugs = { 8.2, 10.6 };

        /// <summary>One 8-pin power connector: a black block with eight square holes in its outer face, a gold pin deep in each, and the clip on top.</summary>
        private void Plug(double x)
        {
            const double pitch = .46, y0 = 4.7, y1 = 6.5, z0 = .12; double wide = 4 * pitch + .1, high = 2 * pitch + .1;
            Box(x, y0 + .2, z0 + high / 2, wide, .4, high, Mat.Black);
            for (int i = 0; i <= 4; i++) Box(x + (i - 2) * pitch, (y0 + y1) / 2, z0 + high / 2, .1, y1 - y0, high, Mat.Black);
            for (int j = 0; j <= 2; j++) Box(x, (y0 + y1) / 2, z0 + .05 + j * pitch, wide, y1 - y0, .1, Mat.Black);
            for (int i = 0; i < 4; i++) for (int j = 0; j < 2; j++) Box(x + (i - 1.5) * pitch, 5.7, z0 + .05 + (j + .5) * pitch, .17, 1.3, .17, Mat.Gold);
            Box(x, y1 - .3, z0 + high + .06, .6, .5, .12, Mat.Black); Box(x, y1 - .1, z0 + high + .16, .6, .1, .12, Mat.Black);
        }

        /// <summary>The board with everything soldered on it. Two cards in the background show it without a cooler.</summary>
        public static MeshBuilder Board()
        {
            var p = new MeshBuilder(); var rnd = new Random(5); Func<double, double, double> R = (a, b) => a + (b - a) * rnd.NextDouble();
            p.Box(0, 0, 0, 30, 12, .16, Mat.Pcb); 
            // PCI Express x16 edge, real measures: 82 contacts every 1 mm, the 1.9 mm notch after the 11th about 5.7 cm from the bracket, 1 cm deep, the hook for the slot's latch behind it
            p.Box(-10.445, -6.48, 0, 1.19, 1, .15, Mat.Pcb); p.Box(-6.005, -6.48, 0, 7.31, 1, .15, Mat.Pcb); p.Box(-2.0, -6.3, 0, .35, .7, .15, Mat.Pcb); p.Box(-1.72, -6.52, 0, .3, .26, .15, Mat.Pcb);
            for (int i = 0; i < 84; i++)                                        // contacts: slightly domed gold, so each one catches the light
                if (i != 11 && i != 12)
                    for (int s = -1; s <= 1; s += 2)
                    {
                        var g = new V3[9, 7];
                        for (int u = 0; u < 9; u++) for (int v = 0; v < 7; v++) { double a = u / 4.0 - 1, b = v / 3.0 - 1; g[u, v] = new V3(-10.93 + i * .103 + b * .037, -6.52 + a * .38, s * (.079 + .014 * (1 - b * b * b * b) * (1 - Math.Pow(a, 8)))); }
                        p.Sheet(g, Mat.Gold, false);
                    }
            p.Box(0, 0, .14, 5, 5, .12, Mat.Chip); for (int s = -1; s <= 1; s += 2) { p.Box(s * 2.36, 0, .23, .28, 5, .1, Mat.Steel); p.Box(0, s * 2.36, .23, 4.44, .28, .1, Mat.Steel); }
            p.Box(0, 0, .28, 2.9, 2.5, .16, Mat.Steel);                         // the GPU itself: a bare mirror in its frame
            var taken = new List<RectangleF> { new RectangleF(-2.7f, -2.7f, 5.4f, 5.4f), new RectangleF(-11.2f, -4.7f, 4.4f, 9), new RectangleF(5.9f, -4.7f, 4.4f, 9), new RectangleF(7, 4.4f, 4.8f, 1.8f) };
            double[,] ram = Memory;
            for (int i = 0; i < ram.GetLength(0); i++)
            {
                bool turn = ram[i, 2] > 0; double x = ram[i, 0], y = ram[i, 1], l = turn ? 1.2 : 1.4, w = turn ? 1.4 : 1.2; taken.Add(new RectangleF((float)(x - l / 2 - .1), (float)(y - w / 2 - .1), (float)l + .2f, (float)w + .2f));
                p.Box(x, y, .11, l - .08, w - .08, .06, Mat.Pcb); p.Box(x, y, .2, l, w, .13, Mat.Chip, .97, .97);
            }
            foreach (double x in Plugs) p.Plug(x);
            foreach (double x0 in new[] { -10.5, 6.6 })
                for (int i = 0; i < 5; i++)
                    for (int j = 0; j < 2; j++) { double y = -4 + i * 1.9, x = x0 + 2.6 + j * .75; p.Box(x0 + j * 1.4, y, .42, 1.05, 1.05, .62, Mat.Black, .9, .9); p.Rod(new V3(x, y, .08), new V3(x, y, .8), .3, Mat.Alu, 24); }
            for (int g = 0; g < 400; g++)                                       // small parts in tidy rows, as on a real board
            {
                bool turn = rnd.Next(2) == 0; double l = R(.12, .24), w = l * .55, x0 = R(-14.2, 13), y0 = g < 80 ? (g % 2 == 0 ? -5.72 : 5.72) : R(-5.2, 5.2); int n = rnd.Next(2, 8); if (g < 80) turn = true;
                var area = new RectangleF((float)(x0 - .2), (float)(y0 - .2), (float)(n * (turn ? w : l) * 1.75 + .3), .4f); if (taken.Exists(q => q.IntersectsWith(area))) continue; taken.Add(area);
                for (int i = 0; i < n; i++)
                {
                    double x = x0 + i * (turn ? w : l) * 1.75; if (x > 14.6) break; Mat m = g % 4 == 0 ? Mat.Steel : Mat.Black; double a = turn ? w : l, b = turn ? l : w;
                    p.Box(x, y0, .12, a, b, .08, m); for (int s = -1; s <= 1; s += 2) p.Box(x + (turn ? 0 : s * l * .5), y0 + (turn ? s * l * .5 : 0), .115, turn ? a : l * .22, turn ? l * .22 : b, .085, Mat.Alu);
                }
            }
            p.Box(-15.6, 0, 1.8, .12, 12.6, 5.6, Mat.Alu);                      // slot bracket, ports, vents
            for (int i = 0; i < 4; i++) { p.Box(-15.7, -4 + i * 1.9, .5, .12, 1.4, .55, Mat.Black); p.Box(-15.74, -4 + i * 1.9, .5, .1, 1, .22, Mat.Gold); p.Box(-14.7, -4 + i * 1.9, .4, 1.7, 1.4, .6, Mat.Steel); }
            for (int i = 0; i < 22; i++) for (int j = 0; j < 4; j++) p.Rod(new V3(-15.72, -5.2 + i * .5, 1.8 + j * .55), new V3(-15.6, -5.2 + i * .5, 1.8 + j * .55), .17, Mat.Black, 6);
            return p;
        }

        /// <summary>Everything that is screwed onto the board: heatsink, fan frame, back plate.</summary>
        public static MeshBuilder Cooler()
        {
            var p = new MeshBuilder(); p.Box(-1, 0, -.34, 29, 11.8, .12, Mat.Plate); p.Box(0, 0, .62, 6.5, 6.5, .35, Mat.Copper);
            for (int i = 0; i < 118; i++) { double x = -14.2 + i * .2425; bool notch = x > 6.9 && x < 11.9; p.Box(x, notch ? -.55 : 0, 2.05, .035, notch ? 9.9 : 11, 2.3, Mat.Alu); }    // fins, open air between them, cut back over the power connectors
            for (int k = 0; k < 2; k++) p.Box(0, -5.2, .95 + k * 2.2, 28.5, .05, .05, Mat.Alu);   // the thin rods that hold them
            p.Box(-3.7, 5.2, .95, 21.1, .05, .05, Mat.Alu); p.Box(13.1, 5.2, .95, 2.3, .05, .05, Mat.Alu); p.Box(0, 5.2, 3.15, 28.5, .05, .05, Mat.Alu);
            for (int k = 0; k < 7; k++)                                         // heatpipes that leave the fins at both ends; e0: at the slot bracket (x = -15.54) they turn earlier and stay behind it
            {
                double y = -4.2 + k * 1.4, e = 15 + .15 * (k % 2), e0 = 14.4 + .12 * (k % 2); var c = new List<V3> { new V3(-2.8, y * .6, .8), new V3(-6, y * .8, 1), new V3(-10, y, 1.3), new V3(-14, y, 1.4) };
                for (int i = 0; i <= 16; i++) { double q = Math.PI * i / 16; c.Add(new V3(-e0 - .55 * Math.Sin(q), y, 2 - .6 * Math.Cos(q))); }
                for (int i = 0; i < 20; i++) c.Add(new V3(-14 + 28 * i / 19.0, y, 2.6));
                for (int i = 0; i <= 16; i++) { double q = Math.PI * i / 16; c.Add(new V3(e + .55 * Math.Sin(q), y, 2 + .6 * Math.Cos(q))); }
                c.Add(new V3(14, y, 1.4)); c.Add(new V3(10, y, 1.3)); c.Add(new V3(6, y * .8, 1)); c.Add(new V3(2.8, y * .6, .8)); p.Pipe(c, .27, Mat.Copper, 24, new V3(0, 1, 0));
            }
            foreach (double x in Fans)                                          // rings, light, what holds the fan
            {
                const int N = 160; double[] rr = { FanR + .12, FanR + .12, FanR + .28, FanR + .5, FanR + .5 }, zz = { 3.45, 4.55, 4.72, 4.72, 3.45 };
                for (int e = 0; e < 4; e++)
                {
                    var s = new V3[2, N]; for (int q = 0; q < N; q++) for (int g = 0; g < 2; g++) s[g, q] = new V3(x + rr[e + g] * Math.Cos(2 * Math.PI * q / N), rr[e + g] * Math.Sin(2 * Math.PI * q / N), zz[e + g]);
                    p.Sheet(s, Mat.Shroud, true);
                }
                var c = new List<V3>(); for (int q = 0; q <= N; q++) c.Add(new V3(x + (FanR + .39) * Math.Cos(2 * Math.PI * q / N), (FanR + .39) * Math.Sin(2 * Math.PI * q / N), 4.74));
                p.Pipe(c, .05, Mat.Led, 10, new V3(0, 0, 1));
                p.Mount(x, Math.PI / 4);
            }
            for (int s = -1; s <= 1; s += 2)                                    // side rails, corner blocks, light strips
            {
                p.Box(0, s * 5.55, 3.95, 30.4, 1.1, 1.3, Mat.Shroud, .99, .55); p.Box(0, s * 5.98, 3.2, 30, .16, .1, Mat.Led);
                foreach (double x in new[] { -14.9, 14.9 }) { p.Box(x, s * 4.6, 3.85, .9, 1.3, 1.4, Mat.Plate); p.Screw(x, s * 4.6, 4.55, .16); }
                foreach (double x in new[] { -4.8, 4.8 }) { p.Box(x, s * 4.75, 3.3, .62, 1.3, .2, Mat.Plate); p.Screw(x, s * 4.42, 3.4, .16); }   // the rail's feet, flat on the fins too
                p.Box(0, s * 6.13, 3.9, 7, .12, .8, Mat.Lit);
                for (int i = 0; i < 60; i++) if (Math.Abs(-14 + i * .475) > 3.8) p.Box(-14 + i * .475, s * 6.06, 3.9, .2, .12, .8, Mat.Black);
            }
            return p;
        }

        public static MeshBuilder Rotor()
        {
            var p = new MeshBuilder(); p.Rod(new V3(0, 0, -.1), new V3(0, 0, .5), 1.15, Mat.Black, 64, 1.05); p.Rod(new V3(0, 0, .5), new V3(0, 0, .52), 1.0, Mat.Steel, 64, .98); p.Rod(new V3(0, 0, .5), new V3(0, 0, .53), .95, Mat.Lit, 64);
            const int B = 11, K = 48, W = 24;
            for (int q = 0; q < B; q++)
            {
                var top = new V3[K + 1, W + 1]; var low = new V3[K + 1, W + 1];
                for (int i = 0; i <= K; i++)
                    for (int j = 0; j <= W; j++)
                    {
                        double f = (double)i / K, g = (double)j / W, r = 1.05 + (FanR - 1.13) * f, a = 2 * Math.PI * q / B + .62 * Math.Pow(f, 1.4) + (g - .5) * (.62 - .12 * f), z = .52 - .62 * g + .1 * Math.Sin(Math.PI * g);
                        top[i, j] = new V3(r * Math.Cos(a), r * Math.Sin(a), z); low[i, j] = new V3(r * Math.Cos(a), r * Math.Sin(a), z - .05);
                    }
                p.Sheet(top, Mat.Shroud, false); p.Sheet(low, Mat.Shroud, false);
                for (int i = 0; i < K; i++) { p.Flat(Mat.Shroud, top[i, 0], top[i + 1, 0], low[i + 1, 0], low[i, 0]); p.Flat(Mat.Shroud, top[i, W], low[i, W], low[i + 1, W], top[i + 1, W]); }
                for (int j = 0; j < W; j++) p.Flat(Mat.Shroud, top[K, j], top[K, j + 1], low[K, j + 1], low[K, j]);
            }
            var c = new List<V3>(); for (int q = 0; q <= 160; q++) c.Add(new V3(FanR * .995 * Math.Cos(2 * Math.PI * q / 160), FanR * .995 * Math.Sin(2 * Math.PI * q / 160), .2));
            p.Pipe(c, .07, Mat.Shroud, 12, new V3(0, 0, 1)); return p;
        }

        public static MeshBuilder Table() { var p = new MeshBuilder(); p.Flat(Mat.Floor, new V3(-300, -300, -7.2), new V3(300, -300, -7.2), new V3(300, 300, -7.2), new V3(-300, 300, -7.2)); return p; }
    }

    /// <summary>Draws the circuit board's surface: bundles of parallel tracks with 45 degree bends that never cross, vias, pads, white print.
    /// Red = track, green = bare gold, blue = print. 4096 x 1808 pixels for 30.4 x 13.4 cm.</summary>
    internal static class GameBoard
    {
        public static Bitmap Draw()
        {
            const int W = 4096, H = 1808, Cell = 8; var bmp = new Bitmap(W, H, PixelFormat.Format32bppRgb); var rnd = new Random(11); var used = new bool[W / Cell + 1, H / Cell + 1];
            using (Graphics g = Graphics.FromImage(bmp)) using (var via = new SolidBrush(Color.FromArgb(0, 255, 0))) using (var hole = new SolidBrush(Color.Black)) using (var ink = new Pen(Color.FromArgb(0, 0, 255), 2.5f))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Color.Black);
                for (int t = 0; t < 5000; t++)
                {
                    int n = t < 900 ? rnd.Next(6, 15) : rnd.Next(1, 6), dir = rnd.Next(8), parts = rnd.Next(2, 6); const double gap = 9; var c = new List<V3> { new V3(rnd.Next(40, W - 40), rnd.Next(40, H - 40), 0) }; var dirs = new List<int>();
                    for (int k = 0; k < parts; k++) { double a = dir * Math.PI / 4, l = rnd.Next(60, k % 2 == 0 ? 420 : 200) + n * gap; c.Add(c[k] + new V3(Math.Cos(a), Math.Sin(a), 0) * l); dirs.Add(dir); dir += rnd.Next(2) == 0 ? 1 : -1; if (Math.Abs(dir - dirs[0]) > 2) dir = dirs[0]; }
                    var lines = new List<PointF[]>(); var cells = new List<Point>(); bool ok = true;
                    for (int i = 0; i < n && ok; i++)
                    {
                        double off = (i - (n - 1) / 2.0) * gap; var q = new PointF[c.Count];
                        for (int k = 0; k < c.Count; k++)
                        {
                            double a0 = dirs[Math.Max(0, k - 1)] * Math.PI / 4, a1 = dirs[Math.Min(dirs.Count - 1, k)] * Math.PI / 4, m = (a0 + a1) / 2, e = off / Math.Cos((a1 - a0) / 2); q[k] = new PointF((float)(c[k].X - Math.Sin(m) * e), (float)(c[k].Y + Math.Cos(m) * e));
                        }
                        for (int k = 0; k + 1 < q.Length && ok; k++)
                        {
                            double l = Math.Sqrt(Math.Pow(q[k + 1].X - q[k].X, 2) + Math.Pow(q[k + 1].Y - q[k].Y, 2));
                            for (double d = 0; d <= l; d += 5) { int x = (int)(q[k].X + (q[k + 1].X - q[k].X) * d / l), y = (int)(q[k].Y + (q[k + 1].Y - q[k].Y) * d / l); if (x < 16 || y < 16 || x >= W - 16 || y >= H - 16 || used[x / Cell, y / Cell]) { ok = false; break; } cells.Add(new Point(x / Cell, y / Cell)); }
                        }
                        lines.Add(q);
                    }
                    if (!ok) continue;
                    foreach (Point p in cells) for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) used[p.X + x, p.Y + y] = true;
                    using (var pen = new Pen(Color.FromArgb(255, 0, 0), n > 1 ? 4f : 8f)) { pen.LineJoin = LineJoin.Round; foreach (PointF[] q in lines) g.DrawLines(pen, q); }
                    for (int i = 0; i < n; i++) foreach (PointF e in new[] { lines[i][0], lines[i][lines[i].Length - 1] }) { float r = n > 1 ? 4f : 8f; g.FillEllipse(via, e.X - r, e.Y - r, 2 * r, 2 * r); g.FillEllipse(hole, e.X - r * .45f, e.Y - r * .45f, r * .9f, r * .9f); }
                }
                using (var f = new Font("Consolas", 17, FontStyle.Bold, GraphicsUnit.Pixel)) using (var b = new SolidBrush(Color.FromArgb(0, 0, 255)))
                {
                    var marks = new List<Rectangle>();
                    for (int i = 0; i < 260; i++)
                    {
                        int x = rnd.Next(30, W - 120), y = rnd.Next(30, H - 170); var box = new Rectangle(x - 12, y - 12, 130, 46); if (marks.Exists(q => q.IntersectsWith(box))) continue; marks.Add(box);
                        g.DrawRectangle(ink, x, y, 34, 20); g.DrawString("RCUL"[i % 4] + rnd.Next(100, 999).ToString(), f, b, x + 38, y);
                    }
                }
            }
            using (Graphics g = Graphics.FromImage(bmp)) using (var f = new Font("Arial", 34, FontStyle.Bold, GraphicsUnit.Pixel)) using (var f2 = new Font("Arial", 22, FontStyle.Regular, GraphicsUnit.Pixel)) using (var b = new SolidBrush(Color.FromArgb(0, 0, 255)))
            {
                // names of the chips: they stand on the board, so what is printed here shows on their tops (the shader's Chip surface)
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias; Func<double, float> X = x => (float)((x / 30.4 + .5) * W), Y = y => (float)(H - (y + 7) / 13.4 * H);
                g.FillRectangle(Brushes.Black, X(-2.5), Y(2.5), X(2.5) - X(-2.5), Y(-2.5) - Y(2.5));
                double[,] ram = MeshBuilder.Memory; GameCard card = MeshBuilder.Card; string size = card.ChipGbit + "Gb" + (card.Gbps > 0 ? "  " + card.Gbps + " Gbps" : "");
                for (int i = 0; i < ram.GetLength(0); i++)
                {
                    g.ResetTransform(); g.TranslateTransform(X(ram[i, 0]), Y(ram[i, 1])); if (ram[i, 2] > 0) g.RotateTransform(90);
                    g.FillRectangle(Brushes.Black, -98, -84, 196, 168); g.DrawString(card.Memory, f, b, -80, -58); g.DrawString(size, f2, b, -78, -14); g.DrawString("CL" + (2600 + i * 7) + " KR", f2, b, -78, 14); g.FillEllipse(b, 58, 46, 14, 14);
                }
            }
            bmp.RotateFlip(RotateFlipType.RotateNoneFlipY); return bmp;
        }
    }

    /// <summary>The prints on the fan hubs and the side: red = silver paint, blue = lit. The lab's name on top (lit side), the GPU's model under it (PCI-E side), hub bottom left.</summary>
    internal static class GameDecal
    {
        public static Bitmap Draw()
        {
            var bmp = new Bitmap(2048, 2048, PixelFormat.Format32bppRgb); Color paint = Color.FromArgb(255, 0, 0), lit = Color.FromArgb(0, 0, 255);
            using (Graphics g = Graphics.FromImage(bmp)) using (var mid = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias; g.Clear(Color.Black);
                using (var f = new Font("Segoe UI", 150, FontStyle.Bold, GraphicsUnit.Pixel)) using (var b = new SolidBrush(lit)) { g.DrawString("G P U   C U R V E   L A B", f, b, new RectangleF(0, 0, 2048, 256), mid); g.DrawString(string.Join(" ", MeshBuilder.Card.Model.ToCharArray()), f, b, new RectangleF(0, 256, 2048, 256), mid); }
                using (var a = new Pen(paint, 10)) using (var c = new Pen(lit, 26) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) using (var t = new Pen(paint, 5))
                {
                    g.DrawEllipse(a, 60, 1084, 904, 904); g.DrawEllipse(t, 100, 1124, 824, 824);
                    for (int i = 0; i < 72; i++) { double q = i * Math.PI / 36; float r0 = i % 6 == 0 ? 370 : 392; g.DrawLine(t, 512 + r0 * (float)Math.Cos(q), 1536 + r0 * (float)Math.Sin(q), 512 + 408 * (float)Math.Cos(q), 1536 + 408 * (float)Math.Sin(q)); }
                    g.DrawLines(a, new[] { new PointF(300, 1330), new PointF(300, 1680), new PointF(740, 1680) }); g.DrawBezier(c, 330, 1650, 430, 1640, 450, 1420, 560, 1410); g.DrawLine(c, 560, 1410, 725, 1410);
                }
                using (var f = new Font("Segoe UI", 64, FontStyle.Bold, GraphicsUnit.Pixel)) using (var b = new SolidBrush(paint)) g.DrawString("CURVE LAB", f, b, new RectangleF(212, 1700, 600, 90), mid);
            }
            bmp.RotateFlip(RotateFlipType.RotateNoneFlipY); return bmp;
        }
    }

    /// <summary>4 x 4 matrices, column by column as OpenGL wants them.</summary>
    internal static class M4
    {
        public static float[] Mul(float[] a, float[] b)
        {
            var r = new float[16];
            for (int c = 0; c < 4; c++) for (int i = 0; i < 4; i++) r[c * 4 + i] = a[i] * b[c * 4] + a[4 + i] * b[c * 4 + 1] + a[8 + i] * b[c * 4 + 2] + a[12 + i] * b[c * 4 + 3];
            return r;
        }
        public static float[] Move(double x, double y, double z) { return new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, (float)x, (float)y, (float)z, 1 }; }
        public static float[] RotX(double a) { float c = (float)Math.Cos(a), s = (float)Math.Sin(a); return new float[] { 1, 0, 0, 0, 0, c, s, 0, 0, -s, c, 0, 0, 0, 0, 1 }; }
        public static float[] RotZ(double a) { float c = (float)Math.Cos(a), s = (float)Math.Sin(a); return new float[] { c, s, 0, 0, -s, c, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }; }
        public static float[] Look(V3 eye, V3 at)
        {
            V3 f = (at - eye).Unit(), s = V3.Cross(f, new V3(0, 0, 1)).Unit(), u = V3.Cross(s, f);
            return new float[] { (float)s.X, (float)u.X, (float)-f.X, 0, (float)s.Y, (float)u.Y, (float)-f.Y, 0, (float)s.Z, (float)u.Z, (float)-f.Z, 0, (float)-V3.Dot(s, eye), (float)-V3.Dot(u, eye), (float)V3.Dot(f, eye), 1 };
        }
        public static float[] Lens(double fovY, double aspect, double n, double f)
        {
            double t = 1 / Math.Tan(fovY / 2); return new float[] { (float)(t / aspect), 0, 0, 0, 0, (float)t, 0, 0, 0, 0, (float)((f + n) / (n - f)), -1, 0, 0, (float)(2 * f * n / (n - f)), 0 };
        }
        public static float[] Inverse(float[] m)
        {
            var a = new double[4, 8];
            for (int i = 0; i < 4; i++) { for (int j = 0; j < 4; j++) a[i, j] = m[j * 4 + i]; a[i, i + 4] = 1; }
            for (int c = 0; c < 4; c++)
            {
                int p = c; for (int i = c + 1; i < 4; i++) if (Math.Abs(a[i, c]) > Math.Abs(a[p, c])) p = i;
                for (int j = 0; j < 8; j++) { double t = a[c, j]; a[c, j] = a[p, j]; a[p, j] = t; }
                double d = a[c, c]; for (int j = 0; j < 8; j++) a[c, j] /= d;
                for (int i = 0; i < 4; i++) if (i != c) { double k = a[i, c]; for (int j = 0; j < 8; j++) a[i, j] -= k * a[c, j]; }
            }
            var r = new float[16]; for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) r[j * 4 + i] = (float)a[i, j + 4]; return r;
        }
    }
}
