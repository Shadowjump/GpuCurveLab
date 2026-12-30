// Pictures of every window at a given screen scale and size, and a check that each one fits that screen. Reads the GPU,
// changes nothing on it; works on a copy of the lab's data folder. Run by tests\ui-shots.ps1.
// --rescale 200: the open window changes to that scale first, as when it is moved to another screen; everything after that has to
// look as after a start at that scale (tree.txt: place and font of every control, to compare the two).
// UiShots <copy's parent folder> <picture folder> --shot --dryscan --demopower --uiscale 300 --uiscreen 3840x2064
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace GpuLab
{
    internal static class UiShots
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static string _out; private static int _bad; private static LabForm _lab;

        private static void Shot(Form f, string name)
        {
            Application.DoEvents();
            Rectangle a = UiScale.Area(_lab);
            bool ok = f.Width <= a.Width + 24 && f.Height <= a.Height;   // Windows' invisible side frame may hang over
            string cut = string.Join(", ", Cut(f).ToArray());
            if (!ok) _bad++;
            Console.WriteLine("  {0} {1}: {2}x{3} of {4}x{5}{6}", ok ? "ok " : "BAD", name, f.Width, f.Height, a.Width, a.Height, cut == "" ? "" : "  cut: " + cut);
            if (cut != "") _bad++;
            using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(Point.Empty, f.Size)); b.Save(Path.Combine(_out, name + ".png")); }
        }

        /// <summary>Visible buttons, boxes and labels that reach past their parent's edge.</summary>
        private static IEnumerable<string> Cut(Control p)
        {
            var sc = p as ScrollableControl;
            foreach (Control c in p.Controls)
            {
                if (!c.Visible) continue;
                if (!(p is UpDownBase) && !(sc != null && sc.AutoScroll) && (c.Right > p.ClientSize.Width + 1 || c.Bottom > p.ClientSize.Height + 1)) yield return c.GetType().Name + " \"" + c.Text + "\"";
                var lv = c as ListView;   // table text that ends in "…": room as drawn in LabForm.List (5 px left of a header, 6 of a cell)
                if (lv != null)
                {
                    using (var bold = UiScale.F("Segoe UI", 9f, FontStyle.Bold))
                        foreach (ColumnHeader h in lv.Columns)
                        {
                            if (TextRenderer.MeasureText(h.Text, bold).Width > h.Width - UiScale.S(5) - 1) yield return "header \"" + h.Text + "\"";
                            foreach (ListViewItem it in lv.Items)
                                if (h.Index < it.SubItems.Count && TextRenderer.MeasureText(it.SubItems[h.Index].Text, lv.Font).Width > h.Width - UiScale.S(6) - 1) yield return "cell \"" + it.SubItems[h.Index].Text + "\"";
                        }
                    continue;
                }
                foreach (string s in Cut(c)) yield return s;
            }
        }

        // A message box is no Form and would wait for a click for ever: say what it is and close it.
        private delegate bool Each(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, Each cb, IntPtr l);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr h, int id);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
        private static void CloseBoxes(uint thread)
        {
            EnumThreadWindows(thread, delegate(IntPtr h, IntPtr l)
            {
                var s = new StringBuilder(400); GetClassName(h, s, 400);
                if (s.ToString() != "#32770") return true;
                GetWindowText(GetDlgItem(h, 0xFFFF), s, 400); Console.WriteLine("  --  message: " + s);
                PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }

        private static void Tree(string view, Control p, string at)
        {
            var sb = new StringBuilder(); Tree(p, at, sb); File.AppendAllText(Path.Combine(_out, "tree.txt"), "== " + view + "\r\n" + sb);
        }
        private static void Tree(Control p, string at, StringBuilder sb)
        {
            int i = 0;
            foreach (Control c in p.Controls)
            {
                string me = at + "/" + c.GetType().Name + i++;
                if (c.Visible) sb.AppendFormat("{0} {1} {2} {3} {4} {5:0.0} {6}\r\n", me, c.Left, c.Top, c.Width, c.Height, c.Font.Size, c.Text.Replace("\r", "").Replace("\n", " "));
                Tree(c, me, sb);
            }
        }

        private static void Call(string m, params object[] a) { typeof(LabForm).GetMethod(m, Any).Invoke(_lab, a); }

        private static object Get(string f) { return typeof(LabForm).GetField(f, Any).GetValue(_lab); }

        /// <summary>Runs m, which opens a modal window; takes its picture and closes it.</summary>
        private static void Modal(string m, string name, params object[] a)
        {
            bool seen = false;
            var t = new Timer { Interval = 700 };
            t.Tick += delegate
            {
                Form f = Application.OpenForms.Cast<Form>().LastOrDefault(x => x != _lab && x.Modal);
                if (f == null) return;
                t.Stop(); seen = true; Shot(f, name); f.Close();
            };
            t.Start(); Call(m, a); t.Stop();
            if (!seen) Console.WriteLine("  --  " + name + ": did not open");
        }

        [STAThread]
        private static int Main(string[] args)
        {
            LabPaths.Root = args[0]; _out = args[1];
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            uint ui = GetCurrentThreadId();
            var boxes = new System.Threading.Timer(delegate { CloseBoxes(ui); }, null, 1000, 500);
            Console.WriteLine("scale used: {0:0} %", UiScale.K * 100);
            _lab = new LabForm();
            var go = new Timer { Interval = 6000 };
            go.Tick += delegate
            {
                go.Stop();
                try
                {
                    int rs = Array.IndexOf(args, "--rescale");
                    if (rs > 0)
                    {
                        Call("Rescale", int.Parse(args[rs + 1]) / 100f, UiScale.Area(_lab)); Application.DoEvents();
                        Console.WriteLine("  now: {0:0} %", UiScale.K * 100);
                    }
                    Call("SetView", true); Shot(_lab, "advanced"); Tree("advanced", _lab, "");
                    string pts = Path.Combine(LabPaths.Dir, "points-shot.png");   // --openpoints: opened, drawn and closed by itself
                    if (!File.Exists(pts)) Console.WriteLine("  --  points: did not open");
                    else using (var b = new Bitmap(pts))
                    {
                        Rectangle a = UiScale.Area(_lab); bool ok = b.Width <= a.Width && b.Height <= a.Height; if (!ok) _bad++;
                        Console.WriteLine("  {0} points: {1}x{2} of {3}x{4}", ok ? "ok " : "BAD", b.Width, b.Height, a.Width, a.Height); b.Save(Path.Combine(_out, "points.png"));
                    }
                    Call("SetView", false); Shot(_lab, "simple"); Tree("simple", _lab, "");
                    ((Label)Get("_updTitle")).Text = "Version 9.9.9 is available"; ((Label)Get("_updText")).Text = "You have this version. The lab closes, updates itself and opens again; the curve on your GPU stays as it is.";
                    typeof(LabForm).GetField("_updOn", Any).SetValue(_lab, true); Call("PlaceUpdCard"); Shot((Form)Get("_updPop"), "update");
                    Modal("ShowSettings", "settings"); Modal("ShowManual", "manual");
                    Modal("ShowScanOptions", "options", _lab);
                    Modal("ShowOverlayOptions", "overlay", _lab);
                    Call("OpenMemory");
                    var mem = (Form)Get("_memForm");
                    if (mem != null) { Shot(mem, "memory"); mem.Close(); }
                    Call("SetView", true); Shot(_lab, "advanced-again");
                    if (Environment.GetEnvironmentVariable("GPULAB_GAMETEST") == "1")   // the game scene started by the lab: 12 s of stress, changes nothing on the GPU
                    {
                        var g = new GameRun { Kind = GameKind.Stress, StressSeconds = 12, Full = false, HoldSeconds = 1 }; Call("RunGame", g, "Test", null); string f = Path.Combine(LabPaths.Dir, "load-test.txt");
                        bool ok = g.Finished && g.Checks > 0 && g.BadChecks == 0 && File.Exists(f) && Get("_game") == null; if (!ok) _bad++; Console.WriteLine("  {0} game: {1}", ok ? "ok " : "BAD", File.Exists(f) ? File.ReadAllLines(f).Last() : "no result " + g.Stopped);
                    }
                }
                catch (Exception ex) { _bad++; Console.WriteLine("  BAD " + ex); }
                _lab.Close();
            };
            _lab.Shown += delegate { go.Start(); };
            Application.Run(_lab);
            boxes.Dispose(); return _bad == 0 ? 0 : 1;
        }
    }
}
