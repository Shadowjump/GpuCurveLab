// The pre-donut load (yellow / red procedural shader, one full-screen quad), restored 2026-12-13 for laptop GPUs:
// the donut is so power-dense that a laptop GPU hits its power limit at a low clock (5070 Ti laptop: 2070 MHz @ 795 mV,
// 140 W), while this one settles where games run (2737 MHz @ 1015 mV at the same 140 W). GlLoad picks it (UseFlat).
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// Game-like 3D load: an OpenGL window drawing a heavy procedural fragment shader every frame, no vsync.
    /// In Discrete / MUX mode it runs on the NVIDIA GPU. Intensity 0..1 = fraction of each frame window spent drawing
    /// (lower = like a lighter game / frame cap). Renders from Application.Idle of whatever thread owns the window:
    /// always create it through GlLoad, which gives it a thread of its own.
    /// </summary>
    internal sealed class FlatLoadForm : Form, ILoadForm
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

        internal const string Frag = @"#version 120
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

        private IntPtr _dc, _rc;
        private uint _prog;
        private int _locT, _locIters;
        private D_U1f _u1f;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _intensity = 1.0;
        private bool _timerRes;
        public string Error { get; private set; }
        public string Renderer { get; private set; }
        private long _frames;
        public LoadMix NewMix { set { } }   // the flat load has no mix
        public bool Light { set { } }       // always light
        public long Frames { get { return System.Threading.Interlocked.Read(ref _frames); } }
        /// <summary>0 = draw nothing (the cold check's cool-down); any other value is at least 0.05.</summary>
        public double Intensity { get { return _intensity; } set { _intensity = value <= 0 ? 0 : Math.Max(0.05, Math.Min(1.0, value)); } }

        public FlatLoadForm()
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
                _rc = wglCreateContext(_dc);
                wglMakeCurrent(_dc, _rc);
                Renderer = Marshal.PtrToStringAnsi(glGetString(0x1F01));
                try { Proc<D_Swap>("wglSwapIntervalEXT")(0); } catch { }

                uint sh = Proc<D_CreateShader>("glCreateShader")(0x8B30);
                Proc<D_ShaderSource>("glShaderSource")(sh, 1, new[] { Frag }, null);
                Proc<D_U>("glCompileShader")(sh);
                int ok; Proc<D_GetIv>("glGetShaderiv")(sh, 0x8B81, out ok);
                if (ok == 0)
                {
                    var sb = new StringBuilder(2048); int len;
                    Proc<D_Log>("glGetShaderInfoLog")(sh, 2048, out len, sb);
                    throw new InvalidOperationException("shader: " + sb);
                }
                _prog = Proc<D_R>("glCreateProgram")();
                Proc<D_UU>("glAttachShader")(_prog, sh);
                Proc<D_U>("glLinkProgram")(_prog);
                Proc<D_U>("glUseProgram")(_prog);
                var loc = Proc<D_Loc>("glGetUniformLocation");
                _locT = loc(_prog, "t"); _locIters = loc(_prog, "iters");
                _u1f = Proc<D_U1f>("glUniform1f");
                timeBeginPeriod(1); _timerRes = true;
                Application.Idle += OnIdle;
            }
            catch (Exception ex) { Error = ex.Message; }
        }

        private bool AppIdle() { MSG m; return !PeekMessage(out m, IntPtr.Zero, 0, 0, 0); }

        private void OnIdle(object sender, EventArgs e)
        {
            // Duty cycle over 50 ms windows: draw for intensity × 50 ms, then rest (timer resolution set to 1 ms).
            while (AppIdle() && !IsDisposed)
            {
                double want = _intensity;   // read once: the scan thread changes it
                // Paused: the 0.05 floor used to keep drawing through the cold check's cool-down (GPU kept awake)
                if (want <= 0) { ResetTune(); System.Threading.Thread.Sleep(50); continue; }   // the full-load tuner must not judge a window spanning the pause
                if (want >= 0.999) { DrawFrame(); continue; }
                var win = Stopwatch.StartNew();
                double busy = 50 * want;
                while (win.Elapsed.TotalMilliseconds < busy && !IsDisposed) DrawFrame();
                // One frame can take longer than the whole 50 ms window on a slow GPU: rest in proportion to what was
                // really drawn, or Light / Medium would run at 100 % (audit N-08).
                double drew = win.Elapsed.TotalMilliseconds;
                double rest = Math.Max(50 - drew, Math.Min(500, drew * (1 - want) / want));
                if (rest >= 1) System.Threading.Thread.Sleep((int)rest);
                if (!AppIdle()) break;
            }
        }

        private void DrawFrame()
        {
            if (_rc == IntPtr.Zero) return;
            bool full = _intensity >= 0.999;
            int passes = full ? _passes : 1;
            var sw = Stopwatch.StartNew();
            glViewport(0, 0, ClientSize.Width, ClientSize.Height);
            _u1f(_locIters, 400f);
            for (int i = 0; i < passes; i++)
            {
                _u1f(_locT, (float)_clock.Elapsed.TotalSeconds + i * 0.37f);
                glBegin(7);
                glVertex2f(-1, -1); glVertex2f(1, -1); glVertex2f(1, 1); glVertex2f(-1, 1);
                glEnd();
            }
            SwapBuffers(_dc);
            // Partial loads need glFinish: the duty cycle only means something if "drawing" is the GPU really working.
            // Full load must NOT wait: with glFinish the GPU idles while each frame is presented and the next one is sent,
            // and on a hybrid (Optimus) laptop also while the frame is copied to the integrated GPU. That left an
            // RTX 5050 laptop at 1410 MHz / 24 W with no limit reported (issue #1). The driver's frame queue paces it.
            if (!full) glFinish();
            System.Threading.Interlocked.Increment(ref _frames);
            if (full) TuneFull(sw.Elapsed.TotalMilliseconds);
            else ResetTune();   // a read needs 2 s of unbroken full load: never judge it on a light phase's utilisation
        }

        private void ResetTune() { if (_tuneClock.IsRunning) _tuneClock.Reset(); _frameMsSum = 0; _frameCount = 0; }

        // ---- self-adjusting full load ----
        // Full intensity must keep the GPU busy, or the profile records a clock the GPU only shows half idle. Every
        // 2 s the load reads NVML utilisation; under TargetBusyPct it doubles the passes per frame (more work per
        // present, so the present / copy gap counts for less), up to MaxPasses and a frame no longer than MaxFrameMs.
        // It halves again when a frame takes longer than MaxFrameMs; the result is kept per GPU (flat-load.txt) so the
        // next profile and the scan start there. A rejected profile forgets it (ForgetPasses).
        public const int TargetBusyPct = 95, MaxPasses = 8;
        private const double MaxFrameMs = 80;
        private int _passes = SavedPasses();
        private Nvml _util;
        private readonly Stopwatch _tuneClock = new Stopwatch();
        private double _frameMsSum; private int _frameCount;
        public int Passes { get { return _passes; } }

        private void TuneFull(double frameMs)
        {
            _frameMsSum += frameMs; _frameCount++;
            if (!_tuneClock.IsRunning) { _tuneClock.Start(); return; }
            if (_tuneClock.Elapsed.TotalSeconds < 2) return;
            double avgMs = _frameMsSum / Math.Max(1, _frameCount);
            _tuneClock.Restart(); _frameMsSum = 0; _frameCount = 0;
            if (avgMs > MaxFrameMs && _passes > 1)
            {
                // Too much work per frame now (slower GPU state, other mode than when it was raised): step back down
                // so the value saved per GPU can't stay stuck high (audit N-08).
                _passes = Math.Max(1, _passes / 2); SavePasses(_passes); return;
            }
            if (_passes >= MaxPasses || avgMs * 2 > MaxFrameMs) return;
            try
            {
                if (_util == null) _util = new Nvml();
                if (!_util.Ok) return;
                int busy = _util.Read().LoadPct;
                if (busy < 0 || busy >= TargetBusyPct) return;   // unreadable: leave the work as it is
                _passes = Math.Min(MaxPasses, _passes * 2);
                SavePasses(_passes);
            }
            catch { }
        }

        private static string PassesFile { get { return System.IO.Path.Combine(LabPaths.Dir, "flat-load.txt"); } }

        /// <summary>After a rejected profile: the passes were tuned in a state that gave a wrong result (hybrid mode,
        /// battery, a frame cap), so the next run starts from 1 again (audit N-08).</summary>
        public static void ForgetPasses() { try { System.IO.File.Delete(PassesFile); } catch { } }
        private static int SavedPasses()
        {
            try
            {
                int v;
                if (System.IO.File.Exists(PassesFile) && int.TryParse(System.IO.File.ReadAllText(PassesFile).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out v)) return Math.Max(1, Math.Min(MaxPasses, v));
            }
            catch { }
            return 1;
        }
        private static void SavePasses(int v) { try { LabPaths.WriteAtomic(PassesFile, v.ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch { } }
        /// <summary>For the GPU info report.</summary>
        public static int StoredPasses { get { return SavedPasses(); } }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_util != null) { _util.Dispose(); _util = null; }
            Application.Idle -= OnIdle;
            if (_timerRes) { timeEndPeriod(1); _timerRes = false; }
            if (_rc != IntPtr.Zero) { wglMakeCurrent(IntPtr.Zero, IntPtr.Zero); wglDeleteContext(_rc); _rc = IntPtr.Zero; }
            if (_dc != IntPtr.Zero) { ReleaseDC(Handle, _dc); _dc = IntPtr.Zero; }
            base.OnFormClosed(e);
        }
    }
}
