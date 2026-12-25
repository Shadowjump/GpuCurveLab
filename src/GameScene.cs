using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace GpuLab
{
#pragma warning disable 649   // filled by Load through reflection
    /// <summary>The OpenGL functions newer than Windows' own opengl32.dll. Each field is one, by its real name.</summary>
    internal static class Gl
    {
        public delegate void DV(); public delegate uint DR(); public delegate uint DU_U(uint a); public delegate void DU(uint a); public delegate void DUU(uint a, uint b);
        public delegate void DGen(int n, out uint id); public delegate void DDel(int n, ref uint id); public delegate void DData(uint t, IntPtr size, IntPtr data, uint use);
        public delegate void DSrc(uint s, int n, string[] src, int[] len); public delegate void DIv(uint s, uint name, out int v); public delegate void DLog(uint s, int max, out int len, StringBuilder log);
        public delegate int DLoc(uint p, string name); public delegate void DU1i(int l, int v); public delegate void DU1f(int l, float v); public delegate void DUfv(int l, int n, float[] v); public delegate void DUiv(int l, int n, int[] v); public delegate void DUm(int l, int n, byte tr, float[] v);
        public delegate void DAttr(uint i, int n, uint type, byte norm, int stride, IntPtr off); public delegate void DFbTex(uint t, uint a, uint tex, int level); public delegate void DFbLayer(uint t, uint a, uint tex, int level, int layer); public delegate uint DCheck(uint t);
        public delegate void DBufs(int n, uint[] b); public delegate void DInst(uint mode, int n, uint type, IntPtr off, int inst); public delegate void DSt2(uint t, int lv, uint f, int w, int h); public delegate void DSt3(uint t, int lv, uint f, int w, int h, int d); public delegate bool DSwap(int i); public delegate void DSam(uint s, uint name, int v);
        public static DR glCreateProgram; public static DU_U glCreateShader; public static DU glCompileShader, glLinkProgram, glUseProgram, glDeleteShader, glActiveTexture, glBindVertexArray, glEnableVertexAttribArray, glGenerateMipmap;
        public static DUU glAttachShader, glBindBuffer, glBindFramebuffer; public static DGen glGenVertexArrays, glGenBuffers, glGenFramebuffers, glGenSamplers; public static DSam glSamplerParameteri; public static DUU glBindSampler; public static DData glBufferData; public static DSrc glShaderSource;
        public static DIv glGetShaderiv, glGetProgramiv; public static DLog glGetShaderInfoLog, glGetProgramInfoLog; public static DLoc glGetUniformLocation; public static DU1i glUniform1i; public static DU1f glUniform1f; public static DUfv glUniform3fv; public static DUiv glUniform1iv; public static DUm glUniformMatrix4fv;
        public static DAttr glVertexAttribPointer; public static DFbTex glFramebufferTexture; public static DFbLayer glFramebufferTextureLayer; public static DCheck glCheckFramebufferStatus; public static DBufs glDrawBuffers; public static DInst glDrawElementsInstanced; public static DSt2 glTexStorage2D; public static DSt3 glTexStorage3D; public static DSwap wglSwapIntervalEXT;

        public delegate IntPtr DFence(uint what, uint flags); public delegate uint DWait(IntPtr sync, uint flags, ulong ns); public delegate void DSync(IntPtr sync); public delegate void DGet(uint t, IntPtr off, IntPtr size, IntPtr data);
        public static DFence glFenceSync; public static DWait glClientWaitSync; public static DSync glDeleteSync; public static DGet glGetBufferSubData; public static DGen glGenQueries; public static DUU glBeginQuery; public static DU glEndQuery; public static DIv glGetQueryObjectiv;

        [DllImport("opengl32.dll")] private static extern IntPtr wglGetProcAddress(string name);
        [DllImport("opengl32.dll")] public static extern IntPtr wglCreateContext(IntPtr dc);
        [DllImport("opengl32.dll")] public static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
        [DllImport("opengl32.dll")] public static extern bool wglDeleteContext(IntPtr rc);
        [DllImport("opengl32.dll")] public static extern void glViewport(int x, int y, int w, int h);
        [DllImport("opengl32.dll")] public static extern void glClear(uint mask);
        [DllImport("opengl32.dll")] public static extern void glClearColor(float r, float g, float b, float a);
        [DllImport("opengl32.dll")] public static extern void glEnable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glDisable(uint cap);
        [DllImport("opengl32.dll")] public static extern void glDepthFunc(uint f);
        [DllImport("opengl32.dll")] public static extern void glDepthMask(byte on);
        [DllImport("opengl32.dll")] public static extern void glBlendFunc(uint s, uint d);
        [DllImport("opengl32.dll")] public static extern void glPolygonOffset(float f, float u);
        [DllImport("opengl32.dll")] public static extern void glGenTextures(int n, out uint t);
        [DllImport("opengl32.dll")] public static extern void glBindTexture(uint target, uint t);
        [DllImport("opengl32.dll")] public static extern void glTexParameteri(uint target, uint name, int v);
        [DllImport("opengl32.dll")] public static extern void glTexSubImage2D(uint t, int lv, int x, int y, int w, int h, uint fmt, uint type, IntPtr data);
        [DllImport("opengl32.dll")] public static extern void glDrawArrays(uint mode, int first, int n);
        [DllImport("opengl32.dll")] public static extern void glReadPixels(int x, int y, int w, int h, uint fmt, uint type, IntPtr data);
        [DllImport("opengl32.dll")] public static extern void glGetTexImage(uint target, int level, uint fmt, uint type, IntPtr data);
        [DllImport("opengl32.dll")] public static extern void glFinish();
        [DllImport("opengl32.dll")] public static extern uint glGetError();
        [DllImport("opengl32.dll")] public static extern IntPtr glGetString(uint name);

        private delegate IntPtr DCtx(IntPtr dc, IntPtr share, int[] attribs);
        private static DR _status;
        internal const string LostText = "the GPU crashed and the NVIDIA driver restarted";
        /// <summary>
        /// A context that outlives a driver reset (lose on reset), made current. With a plain one the NVIDIA driver ends the whole program when a clock
        /// under test crashes the GPU (nvoglv64.dll, 0xc0000409; seen on an RTX 5070 at 3225 MHz), and the clocks stay on the GPU.
        /// </summary>
        internal static IntPtr Context(IntPtr dc)
        {
            IntPtr plain = wglCreateContext(dc); wglMakeCurrent(dc, plain); IntPtr f = wglGetProcAddress("wglCreateContextAttribsARB"); if (f == IntPtr.Zero) return plain;
            // version 4.3, robust access, compatibility profile, reset strategy: lose the context
            IntPtr rc = ((DCtx)Marshal.GetDelegateForFunctionPointer(f, typeof(DCtx)))(dc, IntPtr.Zero, new[] { 0x2091, 4, 0x2092, 3, 0x2094, 4, 0x9126, 2, 0x8256, 0x8252, 0 }); if (rc == IntPtr.Zero) return plain;
            wglMakeCurrent(dc, rc); wglDeleteContext(plain); return rc;
        }
        /// <summary>The driver restarted since the last call: this context draws nothing any more.</summary>
        internal static bool Lost() { if (_status != null && _status() != 0) Dead = true; return Dead; }
        /// <summary>A driver restart hit this process while it was drawing: a new OpenGL window would hang in the driver.</summary>
        internal static bool Dead;

        public static void Load()
        {
            IntPtr st = wglGetProcAddress("glGetGraphicsResetStatusARB"); if (st == IntPtr.Zero) st = wglGetProcAddress("glGetGraphicsResetStatus");
            _status = st == IntPtr.Zero ? null : (DR)Marshal.GetDelegateForFunctionPointer(st, typeof(DR));
            foreach (FieldInfo f in typeof(Gl).GetFields(BindingFlags.Static | BindingFlags.Public))
            {
                IntPtr p = wglGetProcAddress(f.Name); if (p == IntPtr.Zero) throw new InvalidOperationException("this graphics driver has no " + f.Name);
                f.SetValue(null, Marshal.GetDelegateForFunctionPointer(p, f.FieldType));
            }
        }
    }
#pragma warning restore 649

    /// <summary>How much work the game scene does per pixel.</summary>
    internal sealed class GameQuality
    {
        public int TexLayers = 3, AoSamples = 20, ShadowTaps = 6, FogSteps = 6, SsrRays = 2, SsrSteps = 40, ShadowSize = 2048, GiRays = 2, GiSteps = 12, Smoke = 120, Dust = 1500;
        public string Fill(string src)
        {
            return src.Replace("TEXLAYERS", TexLayers.ToString()).Replace("AOSAMPLES", AoSamples.ToString()).Replace("SHADOWTAPS", ShadowTaps.ToString()).Replace("FOGSTEPS", FogSteps.ToString()).Replace("SSRRAYS", SsrRays.ToString()).Replace("SSRSTEPS", SsrSteps.ToString()).Replace("GIRAYS", GiRays.ToString()).Replace("GISTEPS", GiSteps.ToString());
        }
    }

    /// <summary>
    /// The game scene: a live 3D film of a graphics card, drawn the way a game draws (geometry, shadows, materials, lights, reflections,
    /// bloom), at a fixed picture size whatever the window is, so its frames per second compare between PCs. Needs a current OpenGL context.
    /// </summary>
    internal sealed class GameScene
    {
        public readonly int W, H; private readonly GameQuality _q;
        private const uint T2 = 0x0DE1, TA = 0x8C1A, FB = 0x8D40, C0 = 0x8CE0, DEPTH = 0x8D00;
        private const int Bloom = 6;

        private sealed class Prog
        {
            public uint Id; private readonly Dictionary<string, int> _loc = new Dictionary<string, int>();
            public int L(string n) { int l; if (!_loc.TryGetValue(n, out l)) _loc[n] = l = Gl.glGetUniformLocation(Id, n); return l; }
            public Prog Use() { Gl.glUseProgram(Id); return this; }
            public Prog F(string n, float v) { Gl.glUniform1f(L(n), v); return this; }
            public Prog V(string n, float[] v) { Gl.glUniform3fv(L(n), v.Length / 3, v); return this; }
            public Prog M(string n, float[] v) { Gl.glUniformMatrix4fv(L(n), v.Length / 16, 0, v); return this; }
            public Prog T(string n, int unit, uint tex, uint target = T2) { Gl.glActiveTexture(0x84C0 + (uint)unit); Gl.glBindTexture(target, tex); Gl.glUniform1i(L(n), unit); return this; }
        }
        private struct Buf { public uint Vao; public int Count; }

        private readonly Prog _mesh, _shadow, _ao, _light, _reflect, _smooth, _down, _up, _final, _show, _lens, _air;
        private readonly Prog _gi; private readonly uint _giT, _giFb, _plain;   // _plain: reads the shadow pictures as numbers
        private readonly Buf _board, _card, _rotor, _table; private readonly uint _empty;
        private readonly uint[] _tx = new uint[5], _shadowFb = new uint[4], _hist = new uint[4], _histFb = new uint[4], _glow = new uint[Bloom], _glowFb = new uint[Bloom];
        private readonly uint _alb, _nrm, _emi, _vel, _dep, _gFb, _aoT, _aoFb, _col, _colFb, _ref, _refFb, _out, _outFb, _shadowT;
        private readonly float[] _cards = new float[9 * 16], _lp, _lc, _lvp = new float[64], _rings = new float[81];
        private readonly float[] _led = new float[27];
        /// <summary>Seconds the camera takes for one full turn; the film then repeats without a seam.</summary>
        public const double Lap = 40;
        private float[] _fans, _fansWas, _vpWas; private int _n;
        public int Triangles { get; private set; }

        private bool _cut = true;
        /// <summary>The next picture has nothing to do with the last one (the film jumps): blend and streak nothing.</summary>
        public void Cut() { _cut = true; _fans = null; _vpWas = null; }

        /// <summary>An error was found: every light on the card pulses red. Never in the fixed picture of the check, which must stay the same.</summary>
        public bool Alarm;
        private bool _checking; private int[] _good, _odd;
        /// <summary>
        /// Draws one fixed picture out of sight and compares it with the first one: a stable GPU repeats it to the last pixel. Returns the number of
        /// wrong pixels, -1 = this was the first. The driver may swap in another build of a shader, which changes pixels for good: a changed picture
        /// that comes out the same twice is the new reference, not an error. Unless the surface textures changed too: nothing writes to them after the
        /// start, so then the graphics memory lost bits, and a lost bit also comes out the same every time.
        /// </summary>
        public int CheckPicture()
        {
            int[] a = Fixed(); if (_good == null) { _good = a; _sum = TextureSum(); return -1; } return Judge(a);
        }
        private int Judge(int[] a)
        {
            int wrong = Differs(_good, a); if (wrong == 0) return 0;
            _odd = Fixed(); if (Differs(a, _odd) == 0 && Gl.glGetError() == 0 && TextureSum() == _sum) { _good = a; Swaps++; return 0; } return wrong;
        }
        private ulong _sum;
        /// <summary>One number over every pixel of the surface textures as they are in the graphics memory now (about 0.2 s).</summary>
        private ulong TextureSum()
        {
            int[,] size = { { 4096, 4096 }, { 4096, 4096 }, { 4096, 4096 }, { 4096, 1808 }, { 2048, 2048 } }; var px = new int[4096 * 4096]; ulong h = 14695981039346656037;
            for (int i = 0; i < 5; i++)
                for (int l = 0; Math.Max(size[i, 0], size[i, 1]) >> l > 0; l++)
                {
                    int n = Math.Max(1, size[i, 0] >> l) * Math.Max(1, size[i, 1] >> l), level = l; Array.Clear(px, 0, n); Gl.glActiveTexture(0x84C0); Gl.glBindTexture(T2, _tx[i]); Pin(px, p => Gl.glGetTexImage(T2, level, 0x80E1, 0x1401, p));
                    for (int k = 0; k < n; k++) h = unchecked((h ^ (uint)px[k]) * 1099511628211);
                }
            return h;
        }
        /// <summary>How often a changed picture repeated itself (CheckPicture).</summary>
        public int Swaps { get; private set; }
        private static int Differs(int[] a, int[] b) { int n = 0; for (int i = 0; i < a.Length; i++) if (((a[i] ^ b[i]) & 0xFFFFFF) != 0) n++; return n; }
        private void DrawFixed()
        {
            float[] fans = _fans, vp = _vpWas; bool cut = _cut; int n = _n; _fans = null; _vpWas = null; _cut = true; _n = 0; _checking = true;
            try { Render(5.3); } finally { _checking = false; _fans = fans; _vpWas = vp; _cut = cut; _n = n; }
        }
        private int[] Fixed() { DrawFixed(); var px = new int[W * H]; Gl.glBindFramebuffer(FB, _outFb); Pin(px, p => Gl.glReadPixels(0, 0, W, H, 0x80E1, 0x1401, p)); return px; }

        private uint _back; private IntPtr _backDone; private int[] _px;
        /// <summary>CheckPicture without holding up the film: StartCheck draws the picture and lets the GPU copy it, EndCheck (called once per picture
        /// of the film) compares it when the copy is there. EndCheck: null = not yet.</summary>
        public void StartCheck()
        {
            if (_back == 0) { Gl.glGenBuffers(1, out _back); Gl.glBindBuffer(0x88EB, _back); Gl.glBufferData(0x88EB, new IntPtr(4L * W * H), IntPtr.Zero, 0x88E1); _px = new int[W * H]; }
            DrawFixed(); Gl.glBindBuffer(0x88EB, _back); Gl.glBindFramebuffer(FB, _outFb); Gl.glReadPixels(0, 0, W, H, 0x80E1, 0x1401, IntPtr.Zero); Gl.glBindBuffer(0x88EB, 0); _backDone = Gl.glFenceSync(0x9117, 0);
        }
        public int? EndCheck()
        {
            uint r = Gl.glClientWaitSync(_backDone, 0, 0); if (r == 0x911B) return null; Gl.glDeleteSync(_backDone); _backDone = IntPtr.Zero; if (r == 0x911D) return CheckPicture();   // the wait failed: look the old way
            Gl.glBindBuffer(0x88EB, _back); Pin(_px, p => Gl.glGetBufferSubData(0x88EB, IntPtr.Zero, new IntPtr(4L * W * H), p)); Gl.glBindBuffer(0x88EB, 0);
            return Differs(_good, _px) == 0 ? 0 : Judge((int[])_px.Clone());
        }

        private uint _hud; private Size _hudSize; private bool _hudCentre, _hudAsIs;   // asIs: pixel for pixel
        /// <summary>The numbers drawn over the picture (32bppPArgb, top row first), or none.</summary>
        public void SetHud(Bitmap b, bool centre, bool asIs = false)
        {
            _hudCentre = centre; _hudAsIs = asIs;
            if (b.Size != _hudSize) { _hud = Tex(b.Width, b.Height, 0x8058, true); _hudSize = b.Size; }
            b.RotateFlip(RotateFlipType.RotateNoneFlipY); Gl.glActiveTexture(0x84C0); Gl.glBindTexture(T2, _hud); Fill(b);
        }

        private static uint Shader(uint type, string src)
        {
            uint s = Gl.glCreateShader(type); Gl.glShaderSource(s, 1, new[] { src }, null); Gl.glCompileShader(s); int ok; Gl.glGetShaderiv(s, 0x8B81, out ok); if (ok != 0) return s;
            var sb = new StringBuilder(4096); int len; Gl.glGetShaderInfoLog(s, 4096, out len, sb); throw new InvalidOperationException("shader: " + sb);
        }
        private Prog Make(string vs, string fs)
        {
            var p = new Prog { Id = Gl.glCreateProgram() }; uint a = Shader(0x8B31, vs), b = Shader(0x8B30, _q.Fill(fs)); Gl.glAttachShader(p.Id, a); Gl.glAttachShader(p.Id, b); Gl.glLinkProgram(p.Id);
            int ok; Gl.glGetProgramiv(p.Id, 0x8B82, out ok); Gl.glDeleteShader(a); Gl.glDeleteShader(b); if (ok != 0) return p;
            var sb = new StringBuilder(4096); int len; Gl.glGetProgramInfoLog(p.Id, 4096, out len, sb); throw new InvalidOperationException("shader link: " + sb);
        }
        private Buf Upload(MeshBuilder m, int instances)
        {
            var r = new Buf { Count = m.Index.Count }; uint vb, ib; Gl.glGenVertexArrays(1, out r.Vao); Gl.glBindVertexArray(r.Vao); Gl.glGenBuffers(1, out vb); Gl.glGenBuffers(1, out ib);
            Gl.glBindBuffer(0x8892, vb); Pin(m.Verts.ToArray(), p => Gl.glBufferData(0x8892, new IntPtr(m.Verts.Count * 4L), p, 0x88E4)); Gl.glBindBuffer(0x8893, ib); Pin(m.Index.ToArray(), p => Gl.glBufferData(0x8893, new IntPtr(m.Index.Count * 4L), p, 0x88E4));
            for (uint i = 0; i < 3; i++) { Gl.glEnableVertexAttribArray(i); Gl.glVertexAttribPointer(i, i < 2 ? 3 : 1, 0x1406, 0, 28, new IntPtr(i * 12)); }
            Triangles += m.Index.Count / 3 * instances; return r;
        }
        private static void Pin(Array a, Action<IntPtr> use) { GCHandle h = GCHandle.Alloc(a, GCHandleType.Pinned); try { use(h.AddrOfPinnedObject()); } finally { h.Free(); } }
        private static uint Tex(int w, int h, uint fmt, bool smooth, int levels = 1, bool repeat = false)
        {
            uint t; Gl.glGenTextures(1, out t); Gl.glBindTexture(T2, t); Gl.glTexStorage2D(T2, levels, fmt, w, h);
            Gl.glTexParameteri(T2, 0x2801, levels > 1 ? 0x2703 : smooth ? 0x2601 : 0x2600); Gl.glTexParameteri(T2, 0x2800, smooth ? 0x2601 : 0x2600);
            if (!repeat) { Gl.glTexParameteri(T2, 0x2802, 0x812F); Gl.glTexParameteri(T2, 0x2803, 0x812F); } else Gl.glTexParameteri(T2, 0x84FE, 16);
            return t;
        }
        private static uint Target(uint depth, params uint[] tex)
        {
            uint f; Gl.glGenFramebuffers(1, out f); Gl.glBindFramebuffer(FB, f); var b = new uint[tex.Length];
            for (int i = 0; i < tex.Length; i++) { b[i] = C0 + (uint)i; Gl.glFramebufferTexture(FB, b[i], tex[i], 0); }
            if (depth != 0) Gl.glFramebufferTexture(FB, DEPTH, depth, 0); Gl.glDrawBuffers(b.Length, b);
            if (Gl.glCheckFramebufferStatus(FB) != 0x8CD5) throw new InvalidOperationException("the picture buffers were refused"); return f;
        }
        private static void Put(float[] to, int i, float[] m) { Array.Copy(m, 0, to, i * 16, 16); }

        private const int Cooled = 7;   // how many of the nine cards wear their cooler
        public GameScene(int w, int h, GameQuality q)
        {
            W = w; H = h; _q = q; MeshBuilder.Card = GameCard.Read();
            _mesh = Make(GameShaders.Mesh, GameShaders.Material); _shadow = Make(GameShaders.Shadow, GameShaders.Nothing); _ao = Make(GameShaders.Full, GameShaders.Occlusion); _light = Make(GameShaders.Full, GameShaders.Light); _reflect = Make(GameShaders.Full, GameShaders.Reflect);
            _smooth = Make(GameShaders.Full, GameShaders.Smooth); _down = Make(GameShaders.Full, GameShaders.Down); _up = Make(GameShaders.Full, GameShaders.Up); _final = Make(GameShaders.Full, GameShaders.Final); _show = Make(GameShaders.Full, GameShaders.Show);
            _air = Make(GameShaders.Air, GameShaders.AirPix); _gi = Make(GameShaders.Full, GameShaders.Bounce); _lens = Make(GameShaders.Full, GameShaders.Lens);
            _board = Upload(MeshBuilder.Board(), 9); _card = Upload(MeshBuilder.Cooler(), Cooled); _rotor = Upload(MeshBuilder.Rotor(), Cooled * 3); _table = Upload(MeshBuilder.Table(), 1); Gl.glGenVertexArrays(1, out _empty);

            _alb = Tex(w, h, 0x8058, false); _nrm = Tex(w, h, 0x881A, false); _emi = Tex(w, h, 0x8C3A, false); _vel = Tex(w, h, 0x822F, false); _dep = Tex(w, h, 0x8CAC, false); _gFb = Target(_dep, _alb, _nrm, _emi, _vel);
            _aoT = Tex(w, h, 0x8229, true); _aoFb = Target(0, _aoT); _col = Tex(w, h, 0x8C3A, true); _colFb = Target(0, _col); _giT = Tex(w, h, 0x8C3A, true); _giFb = Target(0, _giT); _ref = Tex(w, h, 0x8C3A, true); _refFb = Target(0, _ref); _out = Tex(w, h, 0x8058, true); _outFb = Target(0, _out);
            for (int i = 0; i < 4; i++) { _hist[i] = Tex(w, h, 0x8C3A, true); _histFb[i] = Target(0, _hist[i]); }
            for (int i = 0; i < Bloom; i++) { _glow[i] = Tex(Math.Max(1, w >> (i + 1)), Math.Max(1, h >> (i + 1)), 0x8C3A, true); _glowFb[i] = Target(0, _glow[i]); }
            Gl.glGenTextures(1, out _shadowT); Gl.glBindTexture(TA, _shadowT); Gl.glTexStorage3D(TA, 1, 0x8CAC, q.ShadowSize, q.ShadowSize, 4);
            Gl.glTexParameteri(TA, 0x2801, 0x2601); Gl.glTexParameteri(TA, 0x2800, 0x2601); Gl.glTexParameteri(TA, 0x2802, 0x812F); Gl.glTexParameteri(TA, 0x2803, 0x812F); Gl.glTexParameteri(TA, 0x884C, 0x884E); Gl.glTexParameteri(TA, 0x884D, 0x0203);
            Gl.glGenSamplers(1, out _plain); foreach (uint k in new uint[] { 0x2800, 0x2801 }) Gl.glSamplerParameteri(_plain, k, 0x2600); Gl.glSamplerParameteri(_plain, 0x2802, 0x812F); Gl.glSamplerParameteri(_plain, 0x2803, 0x812F); Gl.glSamplerParameteri(_plain, 0x884C, 0);
            for (int i = 0; i < 4; i++) { Gl.glGenFramebuffers(1, out _shadowFb[i]); Gl.glBindFramebuffer(FB, _shadowFb[i]); Gl.glFramebufferTextureLayer(FB, DEPTH, _shadowT, 0, i); Gl.glDrawBuffers(0, new uint[1]); }

            Gl.glDisable(0x0B71); Prog bake = Make(GameShaders.Full, GameShaders.Bake); const int S = 4096;
            for (int i = 0; i < 3; i++) { _tx[i] = Tex(S, S, 0x8058, true, 13, true); Target(0, _tx[i]); Gl.glViewport(0, 0, S, S); bake.Use(); Gl.glUniform1i(bake.L("kind"), i); Screen(); Gl.glBindTexture(T2, _tx[i]); Gl.glGenerateMipmap(T2); }

            for (int i = 3; i < 5; i++)
                using (Bitmap b = i == 3 ? GameBoard.Draw() : GameDecal.Draw()) { _tx[i] = Tex(b.Width, b.Height, 0x8058, true, i == 3 ? 13 : 12, true); Fill(b); Gl.glGenerateMipmap(T2); }

            double[,] at = { { 0, 0, 0, 0, 0 }, { 21, 27, 6, 1.25, -.35 }, { 0, 40, 9, 1.35, 0 }, { -42, 6, 2, .5, .9 }, { 42, 6, 2, .5, -.9 }, { -16, -27, 0, 0, .25 }, { 0, -46, 2, .3, Math.PI }, { -19, 26, 4, 1.15, .35 }, { 18, -27, 4, 1.1, Math.PI + .3 } };   // the last two without a cooler
            for (int i = 0; i < 9; i++)
            {
                float[] m = M4.Mul(M4.Move(at[i, 0], at[i, 1], at[i, 2]), M4.Mul(M4.RotZ(at[i, 4]), M4.RotX(at[i, 3]))); Put(_cards, i, m);
                for (int k = 0; k < 3; k++) { float[] r = M4.Mul(m, M4.Move(MeshBuilder.Fans[k], 0, 5.2)); for (int e = 0; e < 3; e++) _rings[(i * 3 + k) * 3 + e] = i < Cooled ? r[12 + e] : -9999; }
            }
            _lp = new float[] { -18, -14, 24, 22, 8, 20, 0, 26, 26, 4, -30, 9 }; _lc = new float[] { 3400, 2900, 2350, 1500, 1950, 2500, 2100, 2100, 2100, 850, 510, 300 };
            for (int i = 0; i < 4; i++) Put(_lvp, i, M4.Mul(M4.Lens(1.75, 1, 4, 160), M4.Look(new V3(_lp[i * 3], _lp[i * 3 + 1], _lp[i * 3 + 2]), new V3(0, i == 2 ? 6 : 0, 0))));
        }

        /// <summary>Copies a picture into the bound texture of the same size.</summary>
        private static void Fill(Bitmap b)
        {
            BitmapData d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, b.PixelFormat); Gl.glTexSubImage2D(T2, 0, 0, 0, b.Width, b.Height, 0x80E1, 0x1401, d.Scan0); b.UnlockBits(d);
        }
        private void Screen() { Gl.glBindVertexArray(_empty); Gl.glDrawArrays(4, 0, 3); }
        private static void Draw(Buf b, int n) { Gl.glBindVertexArray(b.Vao); Gl.glDrawElementsInstanced(4, b.Count, 0x1405, IntPtr.Zero, n); }
        private static double Halton(int i, int b) { double f = 1, r = 0; while (i > 0) { f /= b; r += f * (i % b); i /= b; } return r; }

        /// <summary>Each picture renews the shadows of one lamp instead of all four: only the fans move, so it does not show (SceneLoadForm's light load).</summary>
        public bool OneShadow;

        /// <summary>Draws the film's picture at t seconds into the scene's own buffer (Present shows it).</summary>
        public void Render(double t)
        {
            var fans = new float[27 * 16];
            for (int i = 0; i < 9; i++) { var m = new float[16]; Array.Copy(_cards, i * 16, m, 0, 16); for (int k = 0; k < 3; k++) Put(fans, i * 3 + k, M4.Mul(M4.Mul(m, M4.Move(MeshBuilder.Fans[k], 0, 3.85)), M4.RotZ(t * (7 + .4 * k)))); }
            _fansWas = _fans ?? fans; _fans = fans;
            double a = 2 * Math.PI * t / Lap, c = a - 1.9, R = 22 + 4 * Math.Sin(2 * a + .4); var eye = new V3(R * Math.Cos(c), .82 * R * Math.Sin(c), 12 + 5 * Math.Sin(3 * a + .5)); var aim = new V3(3 * Math.Sin(a), 0, 1.6);
            for (int i = 0; i < 9; i++) { double k = i == 0 ? 0 : .5 + .5 * Math.Sin(a * 4 + i * 1.7); _led[i * 3] = (float)(.10 + .38 * k); _led[i * 3 + 1] = (float)(.62 - .44 * k); _led[i * 3 + 2] = 1; }
            if (Alarm && !_checking) for (int i = 0; i < 9; i++) { _led[i * 3] = (float)(1.15 + .45 * Math.Sin(t * 5)); _led[i * 3 + 1] = .03f; _led[i * 3 + 2] = .02f; }
            float[] view = M4.Look(eye, aim), lens = M4.Lens(.64, (double)W / H, .5, 700), nvp = M4.Mul(lens, view), pvp = _vpWas ?? nvp; _vpWas = nvp;
            var jl = (float[])lens.Clone(); int hi = _n % 16 + 1; jl[8] += (float)((Halton(hi, 2) - .5) * 2 / W); jl[9] += (float)((Halton(hi, 3) - .5) * 2 / H); float[] vp = M4.Mul(jl, view), ivp = M4.Inverse(vp), e = { (float)eye.X, (float)eye.Y, (float)eye.Z };

            Gl.glEnable(0x0B71); Gl.glDepthFunc(0x0201); Gl.glDepthMask(1); Gl.glDisable(0x0BE2);
            Gl.glEnable(0x8037); Gl.glPolygonOffset(1.5f, 2); Gl.glViewport(0, 0, _q.ShadowSize, _q.ShadowSize);
            for (int i = 0; i < 4; i++)
            {
                if (OneShadow && _n >= 4 && i != (_n & 3)) continue;
                Gl.glBindFramebuffer(FB, _shadowFb[i]); Gl.glClear(0x100); var l = new float[16]; Array.Copy(_lvp, i * 16, l, 0, 16);
                _shadow.Use().M("VP", l).M("M", _cards); Draw(_board, 9); Draw(_card, Cooled); _shadow.M("M", fans); Draw(_rotor, Cooled * 3);
            }
            Gl.glDisable(0x8037); Gl.glViewport(0, 0, W, H); Gl.glBindFramebuffer(FB, _gFb); Gl.glClearColor(0, 0, 0, 0); Gl.glClear(0x4100);
            _mesh.Use().M("VP", vp).M("NVP", nvp).M("PVP", pvp).M("IVP", M4.Inverse(nvp)).V("eye", e); for (int i = 0; i < 5; i++) { Gl.glActiveTexture(0x84C0 + (uint)i); Gl.glBindTexture(T2, _tx[i]); } Gl.glUniform1iv(_mesh.L("tx"), 5, new[] { 0, 1, 2, 3, 4 }); _mesh.V("LED", _led);
            _mesh.M("M", _cards).M("PM", _cards); Draw(_board, 9); Draw(_card, Cooled); _mesh.M("M", fans).M("PM", _fansWas); Draw(_rotor, Cooled * 3); _mesh.M("M", M4.Move(0, 0, 0)).M("PM", M4.Move(0, 0, 0)); Draw(_table, 1);

            Gl.glDisable(0x0B71); Common(_ao, _aoFb, vp, ivp, e); Screen();
            Common(_light, _colFb, vp, ivp, e).T("ao", 3, _aoT).T("emi", 4, _emi).T("shw", 5, _shadowT, TA).M("LVP", _lvp).T("shd", 6, _shadowT, TA).V("rings", _rings).V("LED", _led); Gl.glBindSampler(6, _plain); Screen(); Gl.glBindSampler(6, 0);
            Common(_gi, _giFb, vp, ivp, e).T("col", 3, _col); Screen();
            Common(_reflect, _refFb, vp, ivp, e).T("col", 3, _col).T("ao", 4, _aoT).T("gi", 5, _giT); Screen();
            if (_q.Smoke + _q.Dust > 0)
            {
                V3 z = (aim - eye).Unit(), side = V3.Cross(z, new V3(0, 0, 1)).Unit(), up = V3.Cross(side, z); Gl.glEnable(0x0BE2); Gl.glBlendFunc(1, 1);
                _air.Use().M("VP", vp).V("eye", e).V("side", new[] { (float)side.X, (float)side.Y, (float)side.Z }).V("up", new[] { (float)up.X, (float)up.Y, (float)up.Z }).V("rings", _rings).V("LED", _led).V("LP", _lp).V("LC", _lc).F("t", (float)t).F("smoke", _q.Smoke).T("dep", 0, _dep).T("tx", 1, _tx[0]);
                Gl.glBindVertexArray(_empty); Gl.glDrawArrays(4, 0, (_q.Smoke + _q.Dust) * 6); Gl.glDisable(0x0BE2);
            }
            int now = _checking ? 2 : _n & 1, was = _checking ? 3 : 1 - now; Gl.glBindFramebuffer(FB, _histFb[now]); _smooth.Use().T("col", 0, _ref).T("hist", 1, _hist[was]).T("vel", 2, _vel).F("fresh", _cut ? 1 : 0); Screen(); _cut = false;
            Gl.glBindFramebuffer(FB, _refFb); _lens.Use().T("col", 0, _hist[now]).T("dep", 1, _dep).T("vel", 2, _vel).F("focus", (float)Math.Sqrt(V3.Dot(aim - eye, aim - eye)) * .93f); Screen();
            for (int i = 0; i < Bloom; i++) { Gl.glViewport(0, 0, Math.Max(1, W >> (i + 1)), Math.Max(1, H >> (i + 1))); Gl.glBindFramebuffer(FB, _glowFb[i]); _down.Use().T("col", 0, i == 0 ? _ref : _glow[i - 1]).F("first", i == 0 ? 1 : 0); Screen(); }
            Gl.glEnable(0x0BE2); Gl.glBlendFunc(1, 1);
            for (int i = Bloom - 2; i >= 0; i--) { Gl.glViewport(0, 0, Math.Max(1, W >> (i + 1)), Math.Max(1, H >> (i + 1))); Gl.glBindFramebuffer(FB, _glowFb[i]); _up.Use().T("col", 0, _glow[i + 1]); Screen(); }
            Gl.glDisable(0x0BE2); Gl.glViewport(0, 0, W, H); Gl.glBindFramebuffer(FB, _outFb); _final.Use().T("col", 0, _ref).T("glow", 1, _glow[0]); Screen(); _n++;
        }
        private Prog Common(Prog p, uint fb, float[] vp, float[] ivp, float[] eye)
        {
            Gl.glBindFramebuffer(FB, fb); return p.Use().T("dep", 0, _dep).T("nrm", 1, _nrm).T("alb", 2, _alb).M("IVP", ivp).M("NVP", vp).V("eye", eye).V("LP", _lp).V("LC", _lc).F("frame", _n);
        }

        /// <summary>Shows the last picture in a window of this size, black bars where the shapes differ.</summary>
        public void Present(int w, int h)
        {
            Gl.glBindFramebuffer(FB, 0); Gl.glViewport(0, 0, w, h); Gl.glClearColor(0, 0, 0, 1); Gl.glClear(0x4000); double k = Math.Min((double)w / W, (double)h / H); int a = (int)(W * k), b = (int)(H * k);
            Gl.glViewport((w - a) / 2, (h - b) / 2, a, b); _show.Use().T("col", 0, _out); Screen(); if (_hud == 0) return;
            double z = Math.Max(.62, h / 1440.0); if (!_hudCentre) z *= .62; else z = Math.Min(z * 1.15, Math.Min(w * .96 / _hudSize.Width, h * .96 / _hudSize.Height)); if (_hudAsIs) z = 1; int hw = (int)(_hudSize.Width * z), hh = (int)(_hudSize.Height * z);
            if (_hudCentre) Gl.glViewport((w - hw) / 2, (h - hh) / 2, hw, hh); else Gl.glViewport(_hudAsIs ? 14 : (int)(40 * z), _hudAsIs ? 14 : (int)(40 * z), hw, hh); Gl.glEnable(0x0BE2); Gl.glBlendFunc(1, 0x0303); _show.Use().T("col", 0, _hud); Screen(); Gl.glDisable(0x0BE2);
        }
        /// <summary>A picture nobody sees, for extra work (SceneLoadForm).</summary>
        internal static uint Hidden(int w, int h) { return Target(0, Tex(w, h, 0x8058, false)); }
        internal static uint Link(string vs, string fs)
        {
            uint p = Gl.glCreateProgram(), b = Shader(0x8B30, fs), a = vs == null ? 0 : Shader(0x8B31, vs); Gl.glAttachShader(p, b); if (a != 0) Gl.glAttachShader(p, a); Gl.glLinkProgram(p); int ok; Gl.glGetProgramiv(p, 0x8B82, out ok); Gl.glDeleteShader(b); if (a != 0) Gl.glDeleteShader(a);
            if (ok == 0) throw new InvalidOperationException("the load's shader did not link"); return p;
        }
        /// <summary>Draws n full pictures of this program into a hidden target; set gives each one its numbers.</summary>
        internal void Behind(uint target, uint prog, int n, Action<int> set, bool blend)
        {
            Gl.glBindFramebuffer(FB, target); Gl.glViewport(0, 0, W, H); Gl.glDisable(0x0B71); Gl.glUseProgram(prog); Gl.glActiveTexture(0x84C0); Gl.glBindTexture(T2, _tx[0]); if (blend) { Gl.glEnable(0x0BE2); Gl.glBlendFunc(0x0302, 0x0303); }
            for (int i = 0; i < n; i++) { set(i); if (blend) Screen(); else { Gl.glBindVertexArray(0); glBegin(7); glVertex2f(-1, -1); glVertex2f(1, -1); glVertex2f(1, 1); glVertex2f(-1, 1); glEnd(); } }
            Gl.glDisable(0x0BE2);
        }
        [DllImport("opengl32.dll")] private static extern void glBegin(uint mode);
        [DllImport("opengl32.dll")] private static extern void glEnd();
        [DllImport("opengl32.dll")] private static extern void glVertex2f(float x, float y);

        public void Save(string file)
        {
            Gl.glBindFramebuffer(FB, _outFb);
            using (var bmp = new Bitmap(W, H, PixelFormat.Format32bppRgb))
            {
                BitmapData d = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb); Gl.glReadPixels(0, 0, W, H, 0x80E1, 0x1401, d.Scan0); bmp.UnlockBits(d);
                bmp.RotateFlip(RotateFlipType.RotateNoneFlipY); bmp.Save(file, ImageFormat.Png);
            }
        }
    }

    /// <summary>A window with the game scene in it. The caller draws: Frame() as fast as the GPU goes.</summary>
    internal class GameForm : Form
    {
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int ChoosePixelFormat(IntPtr dc, ref PFD pfd);
        [DllImport("gdi32.dll")] private static extern bool SetPixelFormat(IntPtr dc, int fmt, ref PFD pfd);
        [DllImport("gdi32.dll")] private static extern bool SwapBuffers(IntPtr dc);
        [StructLayout(LayoutKind.Sequential)]
        private struct PFD { public ushort nSize, nVersion; public uint dwFlags; public byte a0, cColorBits, a1, a2, a3, a4, a5, a6, a7, a8, a9, b0, b1, b2, b3, cDepthBits, b4, b5, b6, b7; public uint c0, c1, c2; }
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        public bool InFront { get { return GetForegroundWindow() == Handle; } }
        private IntPtr _dc, _rc; public GameScene Scene; public string Renderer;

        protected GameForm(bool full, bool esc) : this(full) { _esc = esc; }
        private readonly bool _esc = true;
        public GameForm(bool full)
        {
            Icon = AppIcon.Make(32); Text = "GPU Curve Lab load test · Esc to stop"; BackColor = Color.Black; ClientSize = new Size(1280, 720); StartPosition = FormStartPosition.CenterScreen; KeyPreview = true;
            if (full) { FormBorderStyle = FormBorderStyle.None; WindowState = FormWindowState.Maximized; }
            SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true); KeyDown += (s, e) => { if (_esc && e.KeyCode == Keys.Escape) Close(); };
        }
        public void Start(int w, int h, GameQuality q)
        {
            if (Gl.Dead) throw new InvalidOperationException("the GPU crashed in an earlier load test. Close GPU Curve Lab, open it again and try once more");
            _dc = GetDC(Handle); var p = new PFD { nSize = (ushort)Marshal.SizeOf(typeof(PFD)), nVersion = 1, dwFlags = 0x4 | 0x20 | 0x1, cColorBits = 32 }; SetPixelFormat(_dc, ChoosePixelFormat(_dc, ref p), ref p);
            _rc = Gl.Context(_dc); Renderer = Marshal.PtrToStringAnsi(Gl.glGetString(0x1F01)) ?? "";
            if (!GlLoad.IsNvidia(Renderer)) throw new InvalidOperationException("it would run on \"" + Renderer + "\", not the NVIDIA GPU. Desktop: plug the monitor into the NVIDIA card. Laptop: switch to discrete GPU mode, or set this app to the NVIDIA GPU in Windows graphics settings. Then try again");
            Gl.Load(); Gl.wglSwapIntervalEXT(0); Scene = new GameScene(w, h, q);
        }
        /// <summary>The last picture again, without drawing a new one.</summary>
        public void ShowLast() { Scene.Present(ClientSize.Width, ClientSize.Height); SwapBuffers(_dc); }
        public void Frame(double t)
        {
            Scene.Render(t); Scene.Present(ClientSize.Width, ClientSize.Height); SwapBuffers(_dc);
            if (Gl.Lost()) throw new InvalidOperationException(Gl.LostText + ". This setting is probably not stable on this GPU: choose a lower clock or more voltage");
        }
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_rc != IntPtr.Zero) { Gl.wglMakeCurrent(IntPtr.Zero, IntPtr.Zero); Gl.wglDeleteContext(_rc); _rc = IntPtr.Zero; }
            if (_dc != IntPtr.Zero) { ReleaseDC(Handle, _dc); _dc = IntPtr.Zero; }
            base.OnFormClosed(e);
        }
    }
}
