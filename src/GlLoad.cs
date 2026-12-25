using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>What GlLoad needs from a load window.</summary>
    internal interface ILoadForm
    {
        string Error { get; }
        string Renderer { get; }
        long Frames { get; }
        double Intensity { get; set; }
        /// <summary>The light load (LoadFill under 0, the profile on laptops): little power per MHz.</summary>
        bool Light { set; }
        /// <summary>0..1: heavier than a game.</summary>
        double Extra { set; }
        /// <summary>Pictures compared with the one drawn at the start (GameScene.CheckPicture), and how many had wrong pixels.</summary>
        long Pictures { get; }
        long WrongPictures { get; }
        /// <summary>Compare one now instead of at the next turn.</summary>
        void CheckNow();
    }

    /// <summary>
    /// The scan's load up to 0.3.15: a furry donut (many blended fur shells), no vsync. Only used where the 3D film (SceneLoadForm) can't start.
    /// Intensity 0..1 = fraction of each frame window spent drawing (lower = like a lighter game / frame cap). Renders from Application.Idle of
    /// whatever thread owns the window: always create it through GlLoad, which gives it a thread of its own.
    /// </summary>
    internal sealed class GlLoadForm : Form, ILoadForm
    {
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int ChoosePixelFormat(IntPtr dc, ref PFD pfd);
        [DllImport("gdi32.dll")] private static extern bool SetPixelFormat(IntPtr dc, int fmt, ref PFD pfd);
        [DllImport("gdi32.dll")] private static extern bool SwapBuffers(IntPtr dc);
        [DllImport("opengl32.dll")] private static extern IntPtr wglCreateContext(IntPtr dc);
        [DllImport("opengl32.dll")] private static extern bool wglMakeCurrent(IntPtr dc, IntPtr rc);
        [DllImport("opengl32.dll")] private static extern bool wglDeleteContext(IntPtr rc);
        [DllImport("opengl32.dll")] private static extern IntPtr wglGetProcAddress(string name);
        [DllImport("opengl32.dll")] private static extern void glViewport(int x, int y, int w, int h);
        [DllImport("opengl32.dll")] private static extern void glBegin(uint mode);
        [DllImport("opengl32.dll")] private static extern void glEnd();
        [DllImport("opengl32.dll")] private static extern void glVertex2f(float x, float y);
        [DllImport("opengl32.dll")] private static extern void glFinish();
        [DllImport("opengl32.dll")] private static extern IntPtr glGetString(uint name);
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG m, IntPtr h, uint a, uint b, uint r);

        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr h; public uint m; public IntPtr w, l; public uint t; public int x, y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct PFD
        {
            public ushort nSize, nVersion; public uint dwFlags; public byte iPixelType, cColorBits, cRedBits, cRedShift, cGreenBits, cGreenShift,
            cBlueBits, cBlueShift, cAlphaBits, cAlphaShift, cAccumBits, cAccumRedBits, cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits,
            cDepthBits, cStencilBits, cAuxBuffers, iLayerType, bReserved; public uint dwLayerMask, dwVisibleMask, dwDamageMask;
        }

        private delegate uint D_CreateShader(uint type);
        private delegate void D_ShaderSource(uint s, int n, string[] src, int[] len);
        private delegate void D_U(uint x);
        private delegate uint D_R();
        private delegate void D_UU(uint a, uint b);
        private delegate int D_Loc(uint p, string name);
        private delegate void D_U1f(int loc, float v);
        private delegate void D_GetIv(uint s, uint pname, out int v);
        private delegate void D_Log(uint s, int max, out int len, StringBuilder log);
        private delegate bool D_Swap(int i);

        [DllImport("opengl32.dll")] private static extern void glClear(uint mask);
        [DllImport("opengl32.dll")] private static extern void glClearColor(float r, float g, float b, float a);
        [DllImport("opengl32.dll")] private static extern void glEnable(uint cap);
        [DllImport("opengl32.dll")] private static extern void glDisable(uint cap);
        [DllImport("opengl32.dll")] private static extern void glDepthFunc(uint f);
        [DllImport("opengl32.dll")] private static extern void glDepthMask(byte on);
        [DllImport("opengl32.dll")] private static extern void glBlendFunc(uint s, uint d);
        [DllImport("opengl32.dll")] private static extern void glGenTextures(int n, out uint t);
        [DllImport("opengl32.dll")] private static extern void glBindTexture(uint target, uint t);
        [DllImport("opengl32.dll")] private static extern void glTexParameteri(uint target, uint name, int v);
        [DllImport("opengl32.dll")] private static extern void glTexImage2D(uint target, int level, int ifmt, int w, int h, int border, uint fmt, uint type, byte[] data);
        [DllImport("opengl32.dll")] private static extern uint glGenLists(int n);
        [DllImport("opengl32.dll")] private static extern void glNewList(uint l, uint mode);
        [DllImport("opengl32.dll")] private static extern void glEndList();
        [DllImport("opengl32.dll")] private static extern void glCallList(uint l);
        [DllImport("opengl32.dll")] private static extern void glTexCoord2f(float u, float v);
        [DllImport("opengl32.dll")] private static extern void glNormal3f(float x, float y, float z);
        [DllImport("opengl32.dll")] private static extern void glVertex3f(float x, float y, float z);

        public long Pictures { get { return 0; } }
        public long WrongPictures { get { return 0; } }
        public void CheckNow() { }
        public double Extra { set { } }   // the donut is heavier than a game by itself
        /// <summary>Draw the flat pattern instead of the donut (LoadFill under 0): far less power per MHz.</summary>
        public bool Light { set { _light = value; } }
        private volatile bool _light;
        private bool _lightOn; private int _lightPasses = 1, _lightT, _lightIters; private uint _lightProg;
        internal static int Shells = 40, TexSize = 1024;
        private const double FrameMs = 16;    // one screen update ~16 ms on any GPU: the donut is redrawn as often as that takes

        /// <summary>The flat pattern: hundreds of rounds of slow math per pixel, little power per MHz.</summary>
        internal const string LightFrag = @"#version 120
uniform float t;
uniform float iters;
void main() {
  vec2 uv = gl_FragCoord.xy * 0.003;
  vec3 c = vec3(0.0);
  vec2 z = uv;
  for (float i = 0.0; i < 400.0; i += 1.0) {
    if (i >= iters) break;
    z = vec2(z.x*z.x - z.y*z.y, 2.0*z.x*z.y) * 0.5 + vec2(sin(t + i*0.01), cos(t*0.7 + uv.x));
    c += abs(vec3(sin(z.x*3.0), cos(z.y*2.0), sin(z.x*z.y))) * 0.003;
  }
  gl_FragColor = vec4(fract(c), 1.0);
}";

        private const string Vert = @"#version 120
uniform float t; uniform float h;
varying vec2 uv; varying vec3 n;
void main() {
  vec3 p = gl_Vertex.xyz + gl_Normal * h * 0.22;
  p.y -= h * h * 0.06;
  float a = 0.75 + 0.2 * sin(t * 0.12), b = 0.25 * sin(t * 0.09);
  mat3 rx = mat3(1.0,0.0,0.0, 0.0,cos(a),sin(a), 0.0,-sin(a),cos(a));
  mat3 rz = mat3(cos(b),sin(b),0.0, -sin(b),cos(b),0.0, 0.0,0.0,1.0);
  p = rz * (rx * p); n = rz * (rx * gl_Normal);
  uv = gl_MultiTexCoord0.xy;
  float z = 3.0 - p.z;
  gl_Position = vec4(p.x * 1.55 * 0.5625 * 1.6, p.y * 1.55 * 1.25, z * 1.02 - 1.0, z);
}";
        private const string Frag = @"#version 120
uniform sampler2D fur; uniform float h;
varying vec2 uv; varying vec3 n;
void main() {
  vec2 q = uv * vec2(1.0, 0.4);
  vec4 hair = texture2D(fur, q);
  vec4 s = hair; vec2 w = q * 6.0;   // the work below reads fine detail; only the soft strands above are visible
  for (int i = 0; i < TEXN; i++) s = s * 0.5 + texture2D(fur, w * (1.0 + float(i) * 0.37) + s.xy * 0.01, -8.0) * 0.5;
  vec4 a = s, b = s.yzwx, c = s.zwxy, d = s.wxyz;
  for (int i = 0; i < MATHN; i++) {
    a = a * 0.991 + s; b = b * 0.987 - s; c = c * 0.983 + s; d = d * 0.979 - s;   // plain multiply-adds draw the most power
  }
  float extra = dot(a + b + c + d, vec4(0.000002));
  float strand = h < 0.01 ? 1.0 : smoothstep(h - 0.15, h + 0.25, hair.a + extra) * (1.0 - h) * 0.6;
  float light = 0.35 + 0.65 * max(0.0, dot(normalize(n), vec3(0.35, 0.6, 0.72)));
  vec3 col = mix(vec3(0.16, 0.06, 0.02), vec3(1.0, 0.62, 0.22), h) * (0.75 + 0.3 * hair.r) * light + extra;
  gl_FragColor = vec4(col, strand);
}";
        private IntPtr _dc, _rc;
        private uint _prog, _list;
        private int _passes = 1;
        private int _locT, _locH;
        private D_U1f _u1f;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _intensity = 1.0;
        private bool _timerRes;
        public string Error { get; private set; }
        public string Renderer { get; private set; }
        private long _frames;
        public long Frames { get { return System.Threading.Interlocked.Read(ref _frames); } }
        /// <summary>0 = draw nothing (the cold check's cool-down); any other value is at least 0.05.</summary>
        public double Intensity { get { return _intensity; } set { _intensity = value <= 0 ? 0 : Math.Max(0.05, Math.Min(1.0, value)); } }

        public GlLoadForm()
        {
            Text = "GPU load (close to stop)";
            AutoScaleMode = AutoScaleMode.None;            // the load is the pixel count: same 1280x720 at any DPI
            ClientSize = new Size(1280, 720);
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;      // top-left, so the lab window in the middle stays reachable
            Rectangle wa = Screen.PrimaryScreen.WorkingArea; Location = new Point(wa.Left + 8, wa.Top + 8);
            SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            BackColor = Color.Black;
        }

        protected override bool ShowWithoutActivation { get { return true; } }   // never steal the keyboard from a game / the lab

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // A minimized window (Win+D) has no pixels: frames would keep counting with no load behind them.
            if (WindowState == FormWindowState.Minimized && IsHandleCreated)
                BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) WindowState = FormWindowState.Normal; });
        }

        private T Proc<T>(string name) where T : class
        {
            IntPtr p = wglGetProcAddress(name);
            if (p == IntPtr.Zero) throw new InvalidOperationException("GL function " + name + " missing");
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                _dc = GetDC(Handle);
                PFD pfd = new PFD { nSize = (ushort)Marshal.SizeOf(typeof(PFD)), nVersion = 1, dwFlags = 0x4 | 0x20 | 0x1, cColorBits = 32, cDepthBits = 24 };
                int fmt = ChoosePixelFormat(_dc, ref pfd);
                SetPixelFormat(_dc, fmt, ref pfd);
                _rc = Gl.Context(_dc);
                Renderer = Marshal.PtrToStringAnsi(glGetString(0x1F01));
                try { Proc<D_Swap>("wglSwapIntervalEXT")(0); } catch { }

                BuildProgram();
                MakeFur(); MakeDonut();
                timeBeginPeriod(1); _timerRes = true;
                Application.Idle += OnIdle;
            }
            catch (Exception ex) { Error = ex.Message; }
        }

        private void BuildProgram()
        {
            uint vs = Compile(0x8B31, Vert);
            uint fs = Compile(0x8B30, Frag.Replace("TEXN", "2").Replace("MATHN", "32"));
            uint prog = Proc<D_R>("glCreateProgram")();
            Proc<D_UU>("glAttachShader")(prog, vs); Proc<D_UU>("glAttachShader")(prog, fs);
            Proc<D_U>("glLinkProgram")(prog);
            int linked; Proc<D_GetIv>("glGetProgramiv")(prog, 0x8B82, out linked);
            if (linked == 0) throw new InvalidOperationException("the shader did not link");
            Proc<D_U>("glUseProgram")(prog);
            Proc<D_U>("glDeleteShader")(vs); Proc<D_U>("glDeleteShader")(fs);
            if (_prog != 0) Proc<D_U>("glDeleteProgram")(_prog);
            _prog = prog;
            var loc = Proc<D_Loc>("glGetUniformLocation");
            _locT = loc(_prog, "t"); _locH = loc(_prog, "h");
            _u1f = Proc<D_U1f>("glUniform1f");
        }

        private uint Compile(uint type, string src)
        {
            uint sh = Proc<D_CreateShader>("glCreateShader")(type);
            Proc<D_ShaderSource>("glShaderSource")(sh, 1, new[] { src }, null);
            Proc<D_U>("glCompileShader")(sh);
            int ok; Proc<D_GetIv>("glGetShaderiv")(sh, 0x8B81, out ok);
            if (ok != 0) return sh;
            var sb = new StringBuilder(2048); int len;
            Proc<D_Log>("glGetShaderInfoLog")(sh, 2048, out len, sb);
            throw new InvalidOperationException("shader: " + sb);
        }

        /// <summary>Hair map: random tint in RGB, hair length in A (sparse strands). Same on every run.</summary>
        private static void MakeFur()
        {
            var rnd = new Random(7); byte[] px = new byte[TexSize * TexSize * 4];
            rnd.NextBytes(px);
            for (int i = 3; i < px.Length; i += 4) if (rnd.Next(3) != 0) px[i] = (byte)(px[i] / 5);
            uint tex; glGenTextures(1, out tex); glBindTexture(0x0DE1, tex);
            glTexParameteri(0x0DE1, 0x2801, 0x2703); glTexParameteri(0x0DE1, 0x2800, 0x2601);   // trilinear: hairs thinner than a pixel would flicker
            glTexParameteri(0x0DE1, 0x8191, 1);
            glTexImage2D(0x0DE1, 0, 0x8058, TexSize, TexSize, 0, 0x1908, 0x1401, px);
        }

        private void MakeDonut()
        {
            const int U = 160, V = 80; const double R = 0.95, r = 0.36;
            _list = glGenLists(1); glNewList(_list, 0x1300);
            for (int i = 0; i < U; i++)
            {
                glBegin(8);
                for (int j = 0; j <= V; j++)
                    for (int k = 1; k >= 0; k--)
                    {
                        double a = 2 * Math.PI * (i + k) / U, b = 2 * Math.PI * j / V;
                        double nx = Math.Cos(b) * Math.Cos(a), ny = Math.Sin(b), nz = Math.Cos(b) * Math.Sin(a);
                        glTexCoord2f((float)(i + k) / U, (float)j / V);
                        glNormal3f((float)nx, (float)ny, (float)nz);
                        glVertex3f((float)(R * Math.Cos(a) + r * nx), (float)(r * ny), (float)(R * Math.Sin(a) + r * nz));
                    }
                glEnd();
            }
            glEndList();
            glClearColor(0.05f, 0.06f, 0.09f, 1f);
            glEnable(0x0B71); glDepthFunc(0x0203); glEnable(0x0BE2); glBlendFunc(0x0302, 0x0303);
        }

        private bool AppIdle() { MSG m; return !PeekMessage(out m, IntPtr.Zero, 0, 0, 0); }

        private void OnIdle(object sender, EventArgs e)
        {
            // Duty cycle: draw for about intensity x 50 ms, then rest in proportion to what the drawing really took.
            while (AppIdle() && !IsDisposed)
            {
                double want = _intensity;
                // Paused: the 0.05 floor used to keep drawing through the cold check's cool-down (GPU kept awake)
                if (want <= 0) { System.Threading.Thread.Sleep(50); continue; }
                if (want >= 0.999) { DrawFrame(); continue; }
                var win = Stopwatch.StartNew();
                do DrawFrame(); while (win.Elapsed.TotalMilliseconds < 50 * want && !IsDisposed);
                double rest = Math.Min(500, win.Elapsed.TotalMilliseconds * (1 - want) / want);
                if (rest >= 1) System.Threading.Thread.Sleep((int)rest);
                if (!AppIdle()) break;
            }
        }

        private void DrawFrame()
        {
            if (_rc == IntPtr.Zero) return;
            glViewport(0, 0, ClientSize.Width, ClientSize.Height);
            if (_light) { DrawLight(); return; }
            if (_lightOn) { _lightOn = false; Proc<D_U>("glUseProgram")(_prog); glEnable(0x0B71); glEnable(0x0BE2); }
            _u1f(_locT, (float)_clock.Elapsed.TotalSeconds);
            var sw = Stopwatch.StartNew();
            for (int p = 0; p < _passes; p++)
            {
                glDepthMask(1); glClear(0x4100);
                for (int i = 0; i < Shells; i++)
                {
                    _u1f(_locH, (float)i / Shells);
                    glCallList(_list);
                    if (i == 0) glDepthMask(0);     // the skin hides the far side; the fur layers only blend
                }
            }
            SwapBuffers(_dc);
            glFinish();
            double ms = sw.Elapsed.TotalMilliseconds;
            if (ms < FrameMs * 0.7 && _passes < 64) _passes++;
            else if (ms > FrameMs * 1.5 && _passes > 1) _passes--;
            System.Threading.Interlocked.Increment(ref _frames);
        }

        /// <summary>One screen update of the flat load's shader (FlatLoadForm), as many full-screen passes as take ~16 ms.</summary>
        private void DrawLight()
        {
            if (!_lightOn)
            {
                if (_lightProg == 0)
                {
                    uint fs = Compile(0x8B30, LightFrag), prog = Proc<D_R>("glCreateProgram")();
                    Proc<D_UU>("glAttachShader")(prog, fs); Proc<D_U>("glLinkProgram")(prog);
                    int linked; Proc<D_GetIv>("glGetProgramiv")(prog, 0x8B82, out linked);
                    if (linked == 0) { Error = "the light shader did not link"; return; }
                    Proc<D_U>("glDeleteShader")(fs);
                    var loc = Proc<D_Loc>("glGetUniformLocation"); _lightT = loc(prog, "t"); _lightIters = loc(prog, "iters"); _lightProg = prog;
                }
                Proc<D_U>("glUseProgram")(_lightProg); glDisable(0x0B71); glDisable(0x0BE2); _u1f(_lightIters, 400f); _lightOn = true;
            }
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < _lightPasses; i++)
            {
                _u1f(_lightT, (float)_clock.Elapsed.TotalSeconds + i * 0.37f);
                glBegin(7); glVertex2f(-1, -1); glVertex2f(1, -1); glVertex2f(1, 1); glVertex2f(-1, 1); glEnd();
            }
            SwapBuffers(_dc); glFinish();
            double ms = sw.Elapsed.TotalMilliseconds;
            if (ms < FrameMs * 0.7 && _lightPasses < 64) _lightPasses++;
            else if (ms > FrameMs * 1.5 && _lightPasses > 1) _lightPasses--;
            System.Threading.Interlocked.Increment(ref _frames);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Application.Idle -= OnIdle;
            if (_timerRes) { timeEndPeriod(1); _timerRes = false; }
            if (_rc != IntPtr.Zero) { wglMakeCurrent(IntPtr.Zero, IntPtr.Zero); wglDeleteContext(_rc); _rc = IntPtr.Zero; }
            if (_dc != IntPtr.Zero) { ReleaseDC(Handle, _dc); _dc = IntPtr.Zero; }
            base.OnFormClosed(e);
        }
    }

    /// <summary>
    /// The 3D load on a thread and message loop of its own. The main UI thread is busy with other things
    /// (a dialog, a window being dragged all stop Application.Idle): rendering there would both
    /// stutter the app and make the load look frozen, which the scan would read as a GPU hang. Runs in the helper process only (GlLoad starts it).
    /// </summary>
    internal sealed class GlWindow
    {
        private readonly System.Threading.Thread _thread;
        private readonly System.Threading.ManualResetEvent _ready = new System.Threading.ManualResetEvent(false);
        private volatile Form _form;
        private ILoadForm Lf { get { return _form as ILoadForm; } }
        private volatile bool _closed, _closing;
        private volatile string _startError;

        /// <summary>heavy: the scan's test load (the film even on a laptop, run at a LoadFill share), else the profile's
        /// load (the light one on laptops, see UseFlat).</summary>
        public GlWindow(string title, bool heavy, bool flat)
        {
            _thread = new System.Threading.Thread(delegate()
            {
                try
                {
                    Form f = new SceneLoadForm(); IntPtr start = f.Handle; string no = ((ILoadForm)f).Error;   // asking for the handle starts it, still unseen
                    GlLoad.SceneError = no; if (no != null) { f.Dispose(); f = new GlLoadForm(); }
                    ((ILoadForm)f).Light = flat && !heavy; ((ILoadForm)f).Extra = heavy ? 0 : SceneLoadForm.AsGame; if (no == null) ((SceneLoadForm)f).Checks = heavy;
                    f.Text = title; f.Icon = AppIcon.Make(32);
                    // Close() before the window was up (the wait ran out) finds no handle to post to: close it here, or
                    // a forgotten load window keeps the GPU at full load next to the new one (audit F-13).
                    f.Shown += delegate { _ready.Set(); if (_closing && !f.IsDisposed) f.Close(); };
                    f.FormClosed += delegate { _closed = true; };
                    _form = f;
                    Application.Run(f);
                }
                catch (Exception ex) { _startError = ex.Message; }
                finally { _closed = true; _ready.Set(); }
            }) { IsBackground = true, Name = "GlLoad" };
            _thread.SetApartmentState(System.Threading.ApartmentState.STA);
            _thread.Start();
            if (!_ready.WaitOne(45000)) _startError = "the load window did not open";
        }

        public bool Closed { get { return _closed; } }
        /// <summary>Closed with its X (or Alt+F4), not by us and not by a failure.</summary>
        public bool ClosedByUser { get { return _closed && !_closing && Error == null; } }
        public string Error { get { ILoadForm f = Lf; return _startError ?? (f == null ? null : f.Error); } }
        public string Renderer { get { ILoadForm f = Lf; return f == null ? "" : f.Renderer ?? ""; } }
        public long Frames { get { ILoadForm f = Lf; return f == null ? 0 : f.Frames; } }
        public double Intensity { set { ILoadForm f = Lf; if (f != null) f.Intensity = value; } }
        public bool Light { set { ILoadForm f = Lf; if (f != null) f.Light = value; } }
        public double Extra { set { ILoadForm f = Lf; if (f != null) f.Extra = value; } }
        public long Pictures { get { ILoadForm f = Lf; return f == null ? 0 : f.Pictures; } }
        public long WrongPictures { get { ILoadForm f = Lf; return f == null ? 0 : f.WrongPictures; } }
        public void CheckNow() { ILoadForm f = Lf; if (f != null) f.CheckNow(); }
        /// <summary>The window lost its picture because the GPU crashed: the clock under test failed.</summary>
        public bool Crashed { get { var f = _form as SceneLoadForm; return f != null && f.Crashed; } }
        /// <summary>The text on the picture (the old donut has none).</summary>
        public LoadNote Note { set { var f = _form as SceneLoadForm; if (f != null) f.Note = value; } }
        /// <summary>The 3D film could not start: the old donut runs instead.</summary>
        public bool Fallback { get { return _form is GlLoadForm; } }

        public void Close()
        {
            _closing = true;
            Form f = _form;
            if (f != null && !_closed)
            {
                try { f.BeginInvoke((MethodInvoker)delegate { if (!f.IsDisposed) f.Close(); }); }
                catch (InvalidOperationException) { }
            }
            if (System.Threading.Thread.CurrentThread != _thread && _thread.Join(3000)) { try { _ready.Dispose(); } catch { } }   // thread gone: nothing sets it any more (audit F-16)
        }
    }

    /// <summary>
    /// The lab's end of the 3D load: its window (GlWindow) runs in a helper process, like the CUDA check. A clock that is too high can crash the GPU: the
    /// driver restarts, and a program that was drawing then can never open an OpenGL window again (it hangs in the driver; measured on an RTX 5070,
    /// 610.88), or is ended by the driver. So that process is thrown away, a new one opens and the scan goes on lower.
    /// </summary>
    internal sealed class GlLoad
    {
        private readonly HelperLink _link = new HelperLink();
        private volatile string[] _s;   // the helper's last status line: CudaHelper.Window3D
        private volatile bool _closing; private double _intensity = 1, _extra; private bool _light;

        /// <summary>heavy: the scan's test load (the film even on a laptop, run at a LoadFill share), else the profile's
        /// load (the light one on laptops, see UseFlat).</summary>
        public GlLoad(string title, bool heavy = false)
        {
            _light = UseFlat && !heavy; _extra = heavy ? 0 : SceneLoadForm.AsGame; _link.OnLine = line => { string[] f = line.Split(' '); if (f[0] == "w" && f.Length == 10) _s = f; };
            if (_link.Start("gl") == null) _link.Call("open " + (heavy ? "1 " : "0 ") + (UseFlat ? "1 " : "0 ") + CudaHelper.Pack(title), 60000);
            if (_s != null && _s[9] != "-") SceneError = CudaHelper.Unpack(_s[9]);
        }
        private long Num(int i) { string[] s = _s; long v; return s != null && long.TryParse(s[i], out v) ? v : 0; }
        private bool Died { get { return !_closing && _link.Gone != null && Num(4) == 0; } }

        public bool Closed { get { return _closing || Num(4) != 0 || _link.Gone != null; } }
        /// <summary>Closed with its X (or Alt+F4), not by us and not by a failure.</summary>
        public bool ClosedByUser { get { return !_closing && Num(4) != 0 && Error == null; } }
        public string Error { get { string[] s = _s; if (s != null && s[8] != "-") return CudaHelper.Unpack(s[8]); return Died ? "the 3D window's process ended or stopped answering" : null; } }
        /// <summary>The window lost its picture because the GPU crashed (or took the whole process along): the clock under test failed.</summary>
        public bool Crashed { get { return Num(5) != 0 || (Died && Num(1) > 0); } }
        public string Renderer { get { string[] s = _s; return s == null || s[7] == "-" ? "" : CudaHelper.Unpack(s[7]); } }
        public long Frames { get { return Num(1); } }
        public long Pictures { get { return Num(2); } }
        public long WrongPictures { get { return Num(3); } }
        /// <summary>The 3D film could not start: the old donut runs instead.</summary>
        public bool Fallback { get { return Num(6) != 0; } }
        private void Send() { _link.Send(string.Format(System.Globalization.CultureInfo.InvariantCulture, "set {0:R} {1:R} {2}", _intensity, _extra, _light ? 1 : 0)); }
        public double Intensity { set { if (_intensity == value) return; _intensity = value; Send(); } }
        public bool Light { set { if (_light == value) return; _light = value; Send(); } }
        public double Extra { set { if (_extra == value) return; _extra = value; Send(); } }
        public void CheckNow() { _link.Send("check"); }
        /// <summary>The text on the picture (the old donut has none).</summary>
        public LoadNote Note { set { _link.Send("note " + value.Pack()); } }
        /// <summary>Why the film could not start, for the info report. Null = it runs or was never tried.</summary>
        public static volatile string SceneError;
        /// <summary>After a crash the process may hang in the driver: no long wait for it.</summary>
        public void Close() { bool lost = Crashed; _closing = true; _link.Close(lost ? 700 : 4000); }

        private static int _flat = -1;
        /// <summary>
        /// The PROFILE's load: laptop GPUs ("... Laptop GPU") get the light one, desktop cards the film alone. A heavy load draws so much power per MHz
        /// that a laptop GPU sits at its power limit far down the curve (5070 Ti laptop: 2070 MHz @ 795 mV vs 2737 MHz
        /// @ 1015 mV with the light load, both 140 W; first number = the old donut), so profile and scan would miss the clocks games actually run.
        /// </summary>
        public static bool UseFlat
        {
            get
            {
                if (_flat < 0)
                {
                    try
                    {
                        string n; using (var nv = new Nvml()) n = nv.Name ?? "";   // disposed: no leaked NVML init (audit N-12)
                        _flat = IsLaptopName(n) || HasBattery() ? 1 : 0;
                    }
                    catch { _flat = 0; }
                }
                return _flat == 1;
            }
        }

        /// <summary>Recent drivers say "Laptop GPU"; RTX 20 laptops often say "Max-Q" / "Mobile", or nothing (then HasBattery).</summary>
        public static bool IsLaptopName(string n)
        {
            foreach (string k in new[] { "Laptop", "Max-Q", "Mobile" })
                if (n.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>A system battery = a laptop. (A desktop on a USB UPS can report one too: it then gets the light load,
        /// which only means its profile settles a little higher; nothing unsafe.)</summary>
        private static bool HasBattery()
        {
            try
            {
                BatteryChargeStatus b = SystemInformation.PowerStatus.BatteryChargeStatus;
                return (b & BatteryChargeStatus.NoSystemBattery) == 0 && b != BatteryChargeStatus.Unknown;
            }
            catch { return false; }
        }

        /// <summary>False in hybrid mode when Windows gave the window to the integrated GPU: then it loads the wrong chip.</summary>
        public bool OnNvidia
        {
            get
            {
                return IsNvidia(Renderer);
            }
        }
        internal static bool IsNvidia(string renderer) { string r = (renderer ?? "").ToUpperInvariant(); return r.Contains("NVIDIA") || r.Contains("GEFORCE") || r.Contains("RTX"); }
    }
}
