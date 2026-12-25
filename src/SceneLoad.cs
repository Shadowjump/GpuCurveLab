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

        private double _intensity = 1, _extra; private long _frames; private bool _timer; private volatile bool _light;
        private uint _target, _flat, _heavy; private int _flatT, _flatIters, _heavyT; private double _filmMs = 20, _flatMs = 2, _heavyMs = 2;

        public string Error { get; private set; }
        /// <summary>The clock on the GPU crashed it: the driver restarted.</summary>
        public volatile bool Crashed;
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
        /// <summary>The text on the picture; the picture check reads the film without it.</summary>
        public volatile LoadNote Note;
        private LoadNote _noted; private GameScene _notedOn;
        /// <summary>Only the scan needs the check; the profile runs on the stock curve.</summary>
        public volatile bool Checks;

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
                Start(h * 16 / 9, h, Quality); _big = Scene; _big.CheckPicture(); _target = GameScene.Hidden(h * 16 / 9, h); _small = new GameScene(1280, 720, Small) { OneShadow = true };
                _flat = GameScene.Link(null, GlLoadForm.LightFrag); _flatT = Gl.glGetUniformLocation(_flat, "t"); _flatIters = Gl.glGetUniformLocation(_flat, "iters");
                _heavy = GameScene.Link(GameShaders.Full, Heavy); _heavyT = Gl.glGetUniformLocation(_heavy, "t");
                timeBeginPeriod(1); _timer = true; Application.Idle += OnIdle;
            }
            catch (Exception ex) { Error = ex.Message; }
        }

        /// <summary>The 3D picture is gone for good. Until the scan opens a new window this one says so in red, drawn without the GPU's 3D part.</summary>
        private void Gone(string why)
        {
            Crashed = why == Gl.LostText; Error = why; LoadNote was = _noted;
            var n = new LoadNote { Bad = true, Now = was == null ? null : was.Now, Title = was == null ? "" : was.Title, Check = Crashed ? "ERROR: the GPU crashed" : "ERROR: " + why, Last = Crashed ? "The NVIDIA driver restarted. The scan opens a new window and goes on lower." : null };
            Bitmap b = n.Draw(Math.Max(1, Math.Min(1.5f, UiScale.K))); var p = new PictureBox { Dock = DockStyle.Fill, BackColor = Color.FromArgb(62, 6, 12), Image = b, SizeMode = PictureBoxSizeMode.CenterImage };
            p.Disposed += delegate { b.Dispose(); }; Controls.Add(p); p.BringToFront(); p.Refresh();
        }

        private static bool Free() { Message m; return !PeekMessage(out m, IntPtr.Zero, 0, 0, 0); }
        private void OnIdle(object sender, EventArgs e)
        {
            // Part load: one picture, then a rest in proportion to what it took. Not two or three pictures and a longer rest: that stutters.
            while (Free() && !IsDisposed && Error == null)
            {
                double want = _intensity; if (want <= 0) { Thread.Sleep(50); continue; }
                var t = Stopwatch.StartNew(); try { Draw(want >= .999); if (Gl.Lost()) throw new InvalidOperationException(Gl.LostText); } catch (Exception ex) { Gone(ex.Message); return; } if (want >= .999) continue; double took = t.Elapsed.TotalMilliseconds;
                // The small film keeps a fixed pace (Draw adds work for its share): next to the check a picture takes several times as long, and a rest
                // in proportion to that left 4 pictures a second. The big one rests in proportion, but never so long that it stands still.
                double rest = !_light && want < .5 ? SmallPace - took : Math.Min(40, took * (1 - want) / want); if (rest >= 1) Thread.Sleep((int)rest);
            }
        }

        // Nothing here may wait for the GPU to run dry (glFinish, reading pixels back at once): each time the film stood still for a moment.
        // Its times come from timer queries, read one or more pictures later; the picture check is copied and compared the same way.
        private const double SmallPace = 30;   // ms
        private const int Ahead = 2;   // pictures handed to the GPU before the next one waits: enough that it never idles, few enough that they come evenly
        private readonly IntPtr[] _done = new IntPtr[Ahead]; private int _slot;
        private readonly uint[] _timer2 = new uint[2]; private bool _timing, _reading; private int _timedN; private bool _timedLight, _timedSmall;
        private double _film, _step = .016; private readonly Stopwatch _sinceLast = Stopwatch.StartNew();
        private void ReadTimes(bool small, bool light)
        {
            int ready; Gl.glGetQueryObjectiv(_timer2[1], 0x8867, out ready); if (ready == 0) return; _timing = false; _sinceTimed.Restart();
            if (_timedSmall != small || _timedLight != light) return;   // of the film before the change
            int film, hidden; Gl.glGetQueryObjectiv(_timer2[0], 0x8866, out film); Gl.glGetQueryObjectiv(_timer2[1], 0x8866, out hidden); if (film <= 0 || hidden <= 0) return;
            _filmMs = Near(_filmMs, film / 1e6); double one = Math.Max(.005, hidden / 1e6 / _timedN); if (light) _flatMs = Near(_flatMs, one); else _heavyMs = Near(_heavyMs, one);
        }

        private void Draw(bool full)
        {
            bool drewCheck = false;
            if (_reading) { int? w = _big.EndCheck(); if (Gl.Lost()) throw new InvalidOperationException(Gl.LostText); if (w != null) { _reading = false; if (w > 0) Interlocked.Increment(ref _wrong); Interlocked.Increment(ref _pictures); } }
            else if (Checks && (_checkNow || _sinceCheck.ElapsedMilliseconds >= CheckEvery)) { _checkNow = false; _big.StartCheck(); _reading = drewCheck = true; _sinceCheck.Restart(); }
            bool light = _light, small = light || _intensity < .5;
            double extra = light ? 0 : small ? Math.Max(0, (_intensity * SmallPace - _filmMs) / _filmMs / ExtraShare) : full ? _extra : 0;   // the big film at part load gets none: it only made pictures rarer
            if (Scene != (small ? _small : _big)) { Scene = small ? _small : _big; _filmMs = small ? 5 : 20; }
            // The film moves by the usual time of a picture, not by the clock at this moment: that one jumps with every hiccup of the processor.
            double dt = _sinceLast.Elapsed.TotalSeconds; _sinceLast.Restart(); _step = _step * .9 + Math.Min(dt, _step * 2) * .1; _film += _step;
            bool work = (light || extra > .01) && !(drewCheck && !light);   // the check's picture takes the place of the extra work once
            if (_timing) ReadTimes(small, light);
            bool time = work && !drewCheck && !_timing && _sinceTimed.ElapsedMilliseconds > 250;
            if (time) { if (_timer2[0] == 0) { Gl.glGenQueries(1, out _timer2[0]); Gl.glGenQueries(1, out _timer2[1]); } Gl.glBeginQuery(0x88BF, _timer2[0]); }
            Scene.Render(_film); if (time) Gl.glEndQuery(0x88BF);
            if (work)
            {
                double was = light ? _flatMs : _heavyMs; int n = Math.Max(1, Math.Min(200, (int)Math.Round((light ? Math.Max(LightShare * _filmMs, 16 - _filmMs) : ExtraShare * extra * _filmMs) / was)));
                if (time) Gl.glBeginQuery(0x88BF, _timer2[1]);
                Scene.Behind(_target, light ? _flat : _heavy, n, i => { if (light) { Gl.glUniform1f(_flatT, (float)(_film + i * .37)); Gl.glUniform1f(_flatIters, 400); } else Gl.glUniform1f(_heavyT, i * .013f); }, !light);
                if (time) { Gl.glEndQuery(0x88BF); _timing = true; _timedN = n; _timedLight = light; _timedSmall = small; }
            }
            LoadNote note = Note; Scene.Alarm = note != null && note.Bad; if (note != null && (note != _noted || Scene != _notedOn)) { _noted = note; _notedOn = Scene; using (Bitmap b = note.Draw(Math.Max(1, Math.Min(1.5f, UiScale.K)))) Scene.SetHud(b, false, true); }
            ShowLast();
            if (!full) glFinish();   // part load rests after each picture anyway, and has to know how long it took
            else
            {
                if (_done[_slot] != IntPtr.Zero) { Gl.glClientWaitSync(_done[_slot], 1, 1000000000); Gl.glDeleteSync(_done[_slot]); }
                _done[_slot] = Gl.glFenceSync(0x9117, 0); _slot = (_slot + 1) % Ahead;
            }
            Interlocked.Increment(ref _frames);
        }
        private readonly Stopwatch _sinceTimed = Stopwatch.StartNew();
        private static double Near(double was, double now) { return was * .5 + Math.Min(now, was * 4) * .5; }   // one slow picture (the check had the GPU) must not swing the mix

        protected override void OnFormClosed(FormClosedEventArgs e) { Application.Idle -= OnIdle; if (_timer) { timeEndPeriod(1); _timer = false; } base.OnFormClosed(e); }
    }
}
