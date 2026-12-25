using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace GpuLab
{
    /// <summary>
    /// The load window of the scan and the profile: the load test's 3D film of a graphics card, so voltages are tested with what a game does
    /// (geometry, shadows, materials, reflections). Measured on an RTX 5070 at 2850 MHz / 1045 mV: a heavy game 260-270 W, this film 256 W, the
    /// CUDA check 205 W, the flat pattern 170 W. Next to the film it can draw work out of sight:
    /// Light = most of the time the flat pattern (little power per MHz), for clocks the film itself would push over the power limit;
    /// Extra = 0..1 of the old donut's math (much power per MHz), heavier than a game. Always create it through GlLoad (a thread of its own).
    /// </summary>
    internal sealed class SceneLoadForm : GameForm, ILoadForm
    {
        [DllImport("opengl32.dll")] private static extern void glFinish();
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out Message m, IntPtr hwnd, uint a, uint b, uint remove);

        /// <summary>The film as the load test draws it, with more samples for contact and soft shadows: those add watts (258 -> 265 W) and cost no pictures;
        /// more rays or bounces add none, more texture layers even take some away. Next to the CUDA check on an RTX 5070 it draws 241 W; at 1280x720 with little work per
        /// pixel only 209 W, because the processor could not feed the GPU enough pictures.</summary>
        internal static GameQuality Quality = new GameQuality { AoSamples = 64, ShadowTaps = 24 };
        /// <summary>Its height; 0 = PictureHeight.</summary>
        internal static int High = 0;
        /// <summary>A bigger GPU gets a bigger picture, so the frame rate stays about the same and the processor never holds the GPU back: 1080 lines
        /// for the 6144 cores of an RTX 5070, 2032 for the 21760 of an RTX 5090. More only costs pictures, not watts (5070 next to the check: 1080
        /// lines 241 W at 47 a second, 1440 lines 238 W at 31).</summary>
        internal static int PictureHeight(int cores) { return cores <= 0 ? 1080 : (int)Math.Max(720, Math.Min(2160, Math.Round(1080 * Math.Sqrt(cores / 6144.0) / 16) * 16)); }
        /// <summary>The film of the light load and of low shares, where the check does the work: small and simple, so it still moves.</summary>
        private static readonly GameQuality Small = new GameQuality { Smoke = 30, TexLayers = 1, AoSamples = 8, ShadowTaps = 2, FogSteps = 2, SsrRays = 1, SsrSteps = 12, GiRays = 1, GiSteps = 6 };
        private GameScene _big, _small;
        /// <summary>Time the hidden work gets for each millisecond of film: the light one, and the extra one at its fullest.</summary>
        internal static double LightShare = 4, ExtraShare = 2;
        /// <summary>The extra that makes the film as heavy as a demanding game (RTX 5070: 258 W without it, 279 W with it, 41 pictures a second): the profile's full load on desktop cards.</summary>
        internal const double AsGame = .17;

        private const string Heavy = @"#version 430
in vec2 uv; out vec4 o; uniform sampler2D tex; uniform float t;
void main() { vec4 s = textureLod(tex, uv + t, 2.); for (int i = 0; i < 2; i++) s = s * .5 + textureLod(tex, uv * 6. * (1. + float(i) * .37) + s.xy * .01, 2.) * .5;   // from a small copy that fits the cache: waiting for memory draws less
  vec4 a = s, b = s.yzwx, c = s.zwxy, d = s.wxyz; for (int i = 0; i < 32; i++) { a = a * .991 + s; b = b * .987 - s; c = c * .983 + s; d = d * .979 - s; }   // plain multiply-adds draw the most power
  o = vec4(s.rgb + dot(a + b + c + d, vec4(.000002)), .5); }";

        private readonly Stopwatch _clock = Stopwatch.StartNew(); private double _intensity = 1, _extra; private long _frames; private bool _timer; private volatile bool _light;
        private uint _target, _flat, _heavy; private int _flatT, _flatIters, _heavyT; private double _filmMs = 20, _flatMs = 2, _heavyMs = 2;

        public string Error { get; private set; }
        string ILoadForm.Renderer { get { return Renderer; } }
        public long Frames { get { return Interlocked.Read(ref _frames); } }
        /// <summary>0 = draw nothing (the cold check's cool-down); any other value is at least 0.05.</summary>
        public double Intensity { get { return _intensity; } set { _intensity = value <= 0 ? 0 : Math.Max(.05, Math.Min(1, value)); } }
        public bool Light { set { _light = value; } }
        public double Extra { set { _extra = Math.Max(0, Math.Min(1, value)); } }

        /// <summary>Every CheckEvery ms the film's fixed picture is drawn again and must come out as it did at the start: that tests the graphics
        /// parts of the GPU, which the CUDA check never uses. The first one is taken when the window opens, so the curve must be stock then.</summary>
        private const int CheckEvery = 2000;
        private readonly Stopwatch _sinceCheck = Stopwatch.StartNew(); private volatile bool _checkNow; private long _pictures, _wrong;
        public long Pictures { get { return Interlocked.Read(ref _pictures); } }
        public long WrongPictures { get { return Interlocked.Read(ref _wrong); } }
        public void CheckNow() { _checkNow = true; }

        public SceneLoadForm() : base(false, false)
        {
            AutoScaleMode = AutoScaleMode.None; FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.Manual;   // top-left, so the lab window in the middle stays reachable
            Rectangle wa = Screen.PrimaryScreen.WorkingArea; Location = new Point(wa.Left + 8, wa.Top + 8);
        }
        protected override bool ShowWithoutActivation { get { return true; } }   // never steal the keyboard from a game / the lab
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);   // a minimized window (Win+D) has no pixels
            if (WindowState == FormWindowState.Minimized && IsHandleCreated) BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) WindowState = FormWindowState.Normal; });
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int h = High; if (h == 0) using (var nv = new Nvml()) h = PictureHeight(nv.Cores());
                Start(h * 16 / 9, h, Quality); _big = Scene; _big.CheckPicture(); _target = GameScene.Hidden(h * 16 / 9, h);
                _flat = GameScene.Link(null, GlLoadForm.LightFrag); _flatT = Gl.glGetUniformLocation(_flat, "t"); _flatIters = Gl.glGetUniformLocation(_flat, "iters");
                _heavy = GameScene.Link(GameShaders.Full, Heavy); _heavyT = Gl.glGetUniformLocation(_heavy, "t");
                timeBeginPeriod(1); _timer = true; Application.Idle += OnIdle;
            }
            catch (Exception ex) { Error = ex.Message; }
        }

        private static bool Free() { Message m; return !PeekMessage(out m, IntPtr.Zero, 0, 0, 0); }
        private void OnIdle(object sender, EventArgs e)
        {
            // Duty cycle: draw for about intensity x 50 ms, then rest in proportion to what the drawing really took.
            while (Free() && !IsDisposed)
            {
                double want = _intensity; if (want <= 0) { Thread.Sleep(50); continue; }
                var t = Stopwatch.StartNew(); do Draw(want >= .999); while (want < .999 && t.Elapsed.TotalMilliseconds < 50 * want && !IsDisposed); if (want >= .999) continue;
                double rest = Math.Min(500, t.Elapsed.TotalMilliseconds * (1 - want) / want); if (rest >= 1) Thread.Sleep((int)rest);
            }
        }

        private void Draw(bool full)
        {
            if (_checkNow || _sinceCheck.ElapsedMilliseconds >= CheckEvery)
            {
                _checkNow = false; if (_big.CheckPicture() > 0) Interlocked.Increment(ref _wrong); Interlocked.Increment(ref _pictures); _sinceCheck.Restart();
            }
            bool light = _light; double extra = light ? 0 : _extra; var t = Stopwatch.StartNew();
            bool small = light || _intensity < .5; if (small && _small == null) { _small = new GameScene(1280, 720, Small) { OneShadow = true }; t.Restart(); }
            if (Scene != (small ? _small : _big)) { Scene = small ? _small : _big; _filmMs = small ? 5 : 20; _new = true; }
            Scene.Render(_clock.Elapsed.TotalSeconds);
            if (light || extra > .01)
            {
                // The two are only timed twice a second: waiting for the GPU at every picture left it idle in between (fewer pictures and watts).
                bool time = _new || _sinceTimed.ElapsedMilliseconds > 500; double was = light ? _flatMs : _heavyMs;
                if (time) { glFinish(); t.Restart(); if (_new) { _new = false; } else { Scene.Render(_clock.Elapsed.TotalSeconds); glFinish(); _filmMs = Near(_filmMs, t.Elapsed.TotalMilliseconds); t.Restart(); } }
                int n = Math.Max(1, Math.Min(200, (int)Math.Round((light ? Math.Max(LightShare * _filmMs, 16 - _filmMs) : ExtraShare * extra * _filmMs) / was)));
                Scene.Behind(_target, light ? _flat : _heavy, n, i => { if (light) { Gl.glUniform1f(_flatT, (float)(_clock.Elapsed.TotalSeconds + i * .37)); Gl.glUniform1f(_flatIters, 400); } else Gl.glUniform1f(_heavyT, i * .013f); }, !light);
                if (time) { glFinish(); double one = Near(was, Math.Max(.005, t.Elapsed.TotalMilliseconds / n)); if (light) _flatMs = one; else _heavyMs = one; _sinceTimed.Restart(); }
            }
            ShowLast(); if (!full) glFinish();   // flat out the driver's own queue sets the pace: waiting for each picture left the GPU gaps
            Interlocked.Increment(ref _frames);
        }
        private readonly Stopwatch _sinceTimed = Stopwatch.StartNew(); private bool _new;
        private static double Near(double was, double now) { return was * .5 + Math.Min(now, was * 4) * .5; }   // one slow picture (the check had the GPU) must not swing the mix

        protected override void OnFormClosed(FormClosedEventArgs e) { Application.Idle -= OnIdle; if (_timer) { timeEndPeriod(1); _timer = false; } base.OnFormClosed(e); }
    }
}
