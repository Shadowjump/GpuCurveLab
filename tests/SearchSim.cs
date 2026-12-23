using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace GpuLab {
static class Sim {
    static int bad = 0, runs = 0;
    static void Fail(string s) { bad++; if (bad < 30) Console.WriteLine("FAIL " + s); }
    // edge = highest truly stable clock; limit = lowest clock the GPU can't reach (0 = none); confirmEdge = highest clock surviving the long run
    static ScanRange Range(int below, bool fine) { return new ScanRange { BelowUsualMv = below, StepMv = fine ? ScanRange.FineStepMv : Search.PlanStepMv }; }
    static List<ScanPoint> Plan(List<CurvePoint> c, int typ, int below, bool fine) { return Smart.PlanScan(c, typ, Range(below, fine)).Where(p => p.Scheduled).ToList(); }
    // the voltages 0.3.7 planned: the automatic range must still give exactly these (the journal is keyed by voltage)
    static List<int> Plan037(List<CurvePoint> curve, int typicalMv, int belowMv, bool fine) {
        var plan = new List<int>(); int lo = typicalMv - Math.Max(25, belowMv), last = -100;
        foreach (CurvePoint p in curve) { if (p.VoltageMv < lo || p.VoltageMv > typicalMv + 5 || p.VoltageMv - last < 25) continue; plan.Add(p.VoltageMv); last = p.VoltageMv; }
        if (!fine) return plan;
        var all = new List<int>();
        for (int i = 0; i < plan.Count; i++) {
            all.Add(plan[i]); if (i + 1 == plan.Count) break;
            int a = plan[i], b = plan[i + 1], mid2 = a + b;
            CurvePoint m = curve.Where(p => p.VoltageMv > a && p.VoltageMv < b && all.All(q => q != p.VoltageMv)).OrderBy(p => Math.Abs(2 * p.VoltageMv - mid2)).ThenBy(p => p.VoltageMv).FirstOrDefault();
            if (m != null) all.Add(m.VoltageMv);
        }
        return all;
    }
    // 0.3.11, from a tester's scan after the low-reading fix.
    static void Reopened() {
        int bad0 = bad;
        // 820 mV: done at 2190 by an older scan; 2265 passed, then the user stopped its confirm. Continue goes back to it.
        var a = new ScanPoint { VoltageMv = 820, StockMhz = 2092, State = "done", Scheduled = true };
        foreach (string l in new[] { "PASS 2190", "CONFIRM 2190", "PASS 2190", "DONE 2190", "TEST 2250", "PASS 2250", "TEST 2280", "LIMIT 2280", "TEST 2265", "PASS 2265", "CONFIRM 2265", "STOP 2265" })
            Search.Apply(a, l.Split(' ')[0], int.Parse(l.Split(' ')[1]), 0);
        if (!Smart.HasRoom(a, 300)) Fail("reopen: a stopped confirm above the result is not continued");
        NextStep n = Search.Next(a, 0, 300, 0);
        if (n.Kind != "CONFIRM" || n.Mhz != 2265) Fail("reopen: 820 mV goes on with " + n.Kind + " " + n.Mhz);
        a.State = "done"; Search.Apply(a, "PASS", 2190, 0);
        var b = new ScanPoint { VoltageMv = 820, StockMhz = 2092, State = "done", Scheduled = true, PassMhz = 2265, ConfirmedMhz = 2265, StableMhz = 2265, LimitMhz = 2280 };
        if (Smart.HasRoom(b, 300)) Fail("reopen: a finished row right under its limit is reopened");
        // 995 mV: 2715 from an older scan; 970 mV proved 2880; 2910 and 2895 were over the power limit. Not "done at 2715".
        var c = new ScanPoint { VoltageMv = 995, StockMhz = 2707, State = "testing", Scheduled = true, PassMhz = 2715, ConfirmedMhz = 2715 };
        int tests = 0;
        for (; tests < 10; tests++) {
            n = Search.Next(c, 2880, 300, 0, 60, 300, 2880);
            if (n.Kind != "TEST") break;
            Search.Apply(c, "LIMIT", n.Mhz, 0);
        }
        if (n.Kind != "SKIP" || n.Mhz != 2880 || tests != 2) Fail("reopen: 995 mV ends " + n.Kind + " " + n.Mhz + " after " + tests + " tests");
        var d = new ScanPoint { VoltageMv = 995, StockMhz = 2707, State = "testing", Scheduled = true, PassMhz = 2880, ConfirmedMhz = 2880, LimitMhz = 2895 };
        n = Search.Next(d, 2880, 300, 0, 60, 300, 2880);
        if (n.Kind != "DONE" || n.Mhz != 2880) Fail("reopen: own confirmed 2880 ends " + n.Kind + " " + n.Mhz);
        Console.WriteLine("reopen failures " + (bad - bad0));
    }
    // 0.3.11: the driver reports the stock curve too low while the GPU rests.
    // The driver can answer "65535 MHz" (0xFFFF = no reading): never a clock, and it must not move the profile's usual clock.
    static void NoReading() {
        int bad0 = bad;
        foreach (uint raw in new uint[] { 0, 210, 2647, 3090, 15001, 18001, 65534 }) if (Nvml.Clock(raw) != (int)raw) Fail("clock " + raw + " read as " + Nvml.Clock(raw));
        foreach (uint raw in new uint[] { 65535, 65536, uint.MaxValue }) if (Nvml.Clock(raw) != 0) Fail("no-reading " + raw + " read as " + Nvml.Clock(raw));
        foreach (int lost in new[] { 0, 1, 10, 29, 30 }) {
            var p = new Phase { Name = "Full", SettleSeconds = 0 };
            for (int i = 0; i < 30; i++) p.Samples.Add(new Sample { Time = new DateTime(2026, 1, 1).AddSeconds(i), CoreMhz = Nvml.Clock(i < lost ? 65535u : 2647u), VoltageMv = 1005 });
            Profile.Summarize(p);
            if (p.MedMhz != (lost == 30 ? 0 : 2647)) Fail("profile with " + lost + " of 30 readings lost says " + p.MedMhz);
        }
        Console.WriteLine("no-reading failures " + (bad - bad0));
    }
    static void LowReading() {
        int bad0 = bad;
        Func<int, List<CurvePoint>> curve = low => Enumerable.Range(0, 80).Select(i => new CurvePoint { Slot = i, VoltageMv = 450 + 10 * i, FreqMhz = i < 10 ? 180 : 180 + (i - 9) * 40 - (i > 20 ? low : 0) }).ToList();
        List<CurvePoint> real = curve(0); int at = real.First(p => p.VoltageMv == 1020).BaseMhz;
        var loaded = real.ToDictionary(p => p.Slot, p => p.BaseMhz);
        foreach (int low in new[] { -60, 0, 20, 60, 99, 100, 225, 400 }) foreach (bool file in new[] { false, true }) {
            List<CurvePoint> c = curve(low), l = Smart.Lift(c, file ? loaded : null, 1020, at); string w = "low reading " + low + (file ? " file" : " profile");
            if (low < 100) { if (!ReferenceEquals(c, l)) Fail(w + ": changed"); continue; }
            if (Smart.ReadsLowBy(c, file ? loaded : null, 1020, at) != low) Fail(w + ": says " + Smart.ReadsLowBy(c, file ? loaded : null, 1020, at));
            if (Smart.ReadsLowBy(l, file ? loaded : null, 1020, at) != 0) Fail(w + ": still low after the correction");
            for (int i = 0; i < l.Count; i++) {
                if (l[i].BaseMhz < c[i].BaseMhz || l[i].OffsetMhz != c[i].OffsetMhz) Fail(w + ": point lowered or offset changed");
                if ((file || i > 20) && l[i].BaseMhz != real[i].BaseMhz) Fail(w + ": " + l[i].VoltageMv + " mV is " + l[i].BaseMhz + ", really " + real[i].BaseMhz);
                if (i < 10 && l[i].BaseMhz != 180) Fail(w + ": idle clock raised");
            }
            // offsets from the corrected curve never make the GPU faster than asked once the real curve is back
            Dictionary<int, int> d = Smart.Flatten(l, 1020, at + 100, null, 0);
            foreach (CurvePoint p in real) if (p.BaseMhz + d[p.Slot] > at + 100) Fail(w + ": runs " + (p.BaseMhz + d[p.Slot]) + " at " + p.VoltageMv + " mV");
        }
        if (Smart.ReadsLowBy(curve(225), null, 0, 0) != 0 || Smart.ReadsLowBy(null, loaded, 1020, at) != 0) Fail("low reading: no profile or no curve");
        Console.WriteLine("low-reading failures " + (bad - bad0));
    }
    // GitHub issues 3 and 4 (0.3.8): voltage range and step, test options, unconfirmed memory results, what a step did.
    static void Issues(string dir) {
        int bad0 = bad;
        // the reporter's laptop: 127 points, 450-1237 mV, 6.25 mV apart (shown as whole mV)
        var c = new List<CurvePoint>();
        for (int i = 0; i < 127; i++) { int mv = (int)(450 + 6.25 * i); c.Add(new CurvePoint { Slot = i, VoltageMv = mv, FreqMhz = mv < 493 ? 210 : 210 + (int)((mv - 493) * 2.45), OffsetMhz = 0 }); }
        foreach (int typ in new[] { 700, 881, 955, 1075, 1081, 1237 }) foreach (int below in new[] { 25, 100, 150, 200 }) foreach (bool fine in new[] { false, true }) {
            string got = string.Join(" ", Plan(c, typ, below, fine).Select(p => p.VoltageMv.ToString()).ToArray()), want = string.Join(" ", Plan037(c, typ, below, fine).Select(v => v.ToString()).ToArray());
            if (got != want) Fail("range: automatic " + typ + "-" + below + (fine ? " fine" : "") + " is " + got + ", 0.3.7 gave " + want);
        }
        Func<int, int, int, List<ScanPoint>> sched = (from, to, step) => Smart.PlanScan(c, 1075, new ScanRange { FromMv = from, ToMv = to, StepMv = step }).Where(p => p.Scheduled).ToList();
        var low = sched(695, 800, 25);
        if (low.Count < 4 || low[0].VoltageMv < 695 || low[0].VoltageMv > 706 || low.Last().VoltageMv > 800) Fail("range: 695-800 is " + string.Join(" ", low.Select(p => p.VoltageMv.ToString()).ToArray()));
        if (sched(700, 0, 25).Last().VoltageMv > 1080 || sched(700, 0, 25).Last().VoltageMv < 1050) Fail("range: open top");
        if (sched(700, 800, 5).Count != c.Count(p => p.VoltageMv >= 700 && p.VoltageMv <= 800)) Fail("range: step 5 is not every point");
        if (sched(450, 1237, 5).Count != 127) Fail("range: whole curve " + sched(450, 1237, 5).Count);
        if (sched(1300, 1400, 25).Count != sched(0, 0, 25).Count) Fail("range: nothing in it does not fall back to the automatic one");
        foreach (int step in new[] { 5, 10, 12, 18, 25, 40, 50 }) {
            var p = sched(600, 1000, step); if (p.Count == 0 || p.Select(x => x.VoltageMv).Distinct().Count() != p.Count) Fail("range: step " + step);
            for (int i = 1; i < p.Count; i++) { int d = p[i].VoltageMv - p[i - 1].VoltageMv; if (d <= 0 || d > step + 8) Fail("range: step " + step + " has a gap of " + d); }
        }
        // results outside the range: kept and proven, not tested any further
        {
            string jp = Path.Combine(dir, "scan-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            var j = new Journal(dir, false);
            j.Write("CONFIRM", 881, 1905, ""); j.Write("PASS", 881, 1905, "live 881 mV 1905 MHz 100%"); j.Write("DONE", 881, 1905, "confirmed");
            j.Write("OPTIONS", 0, 0, "9 voltages 875-1075 mV (automatic), every 25 mV");
            j.Write("TEST", 906, 1935, ""); j.Write("PASS", 906, 1935, ""); j.Write("TEST", 931, 1995, ""); j.Write("FAIL", 931, 1995, "x");
            if (j.OpenStep() != null) Fail("range: OPTIONS left a step open");
            var full = Smart.PlanScan(c, 1075, new ScanRange { FromMv = 700, ToMv = 800 }); string m = j.Replay(full, true); var v = Smart.Visible(full);
            if (m != null) Fail("range: crash message " + m);
            ScanPoint done = v.FirstOrDefault(p => p.VoltageMv == 881), open = v.FirstOrDefault(p => p.VoltageMv == 906);
            if (done == null || done.Scheduled || done.ColdDue || !done.NeedsCold || Smart.ProvenAt(v, 881) != 1905) Fail("range: the result outside it is lost");
            if (open == null || open.Todo || open.Finished) Fail("range: an unfinished voltage outside it is still tested");
            if (v.Count(p => p.Todo) != sched(700, 800, 25).Count) Fail("range: to do " + v.Count(p => p.Todo));
            for (int i = 1; i < v.Count; i++) if (v[i].VoltageMv <= v[i - 1].VoltageMv) Fail("range: list not sorted");
            File.Delete(jp);
        }
        // a voltage whose clocks can't be held (no cap) is not "unstable": it was never tested; old journals said so
        {
            var sp = new ScanPoint { Slot = 1, VoltageMv = 760, StockMhz = 937 }; NextStep s = Search.Next(sp, 0, 300, 2285);
            if (s.Kind != "SKIP" || !s.Note.StartsWith("not tested")) Fail("untested: " + s.Kind + " " + s.Note);
            Search.Apply(sp, s.Kind, s.Mhz, 0); if (!sp.Finished || sp.State != "limited" || !sp.Untried) Fail("untested: live state " + sp.State);
            Smart.Reopen(new List<ScanPoint> { sp }, 300); if (!sp.Finished) Fail("untested: the window's plan reads as unfinished");
            sp.State = "planned"; if (Search.Next(sp, 0, 300, 0).Kind != "TEST") Fail("untested: not tried again with a cap");
            var old = new ScanPoint { Slot = 1, VoltageMv = 760, StockMhz = 937 }; Search.Apply(old, "DONE", 0, 0);
            if (old.Finished || old.Touched) Fail("untested: an old DONE 0 without a test still counts as a result");
            var real = new ScanPoint { Slot = 1, VoltageMv = 760, StockMhz = 937 }; Search.Apply(real, "TEST", 930, 0); Search.Apply(real, "FAIL", 930, 0); Search.Apply(real, "DONE", 0, 0);
            if (real.State != "failed") Fail("untested: a tested voltage must stay failed");
        }
        // the climb step and the lowest clock
        foreach (int coarse in new[] { 15, 30, 45, 60 }) foreach (int below in new[] { 60, 300, 600 })
            for (int off = -700; off <= 400; off += 35) {
                var sp = new ScanPoint { Slot = 1, VoltageMv = 700, StockMhz = 1417 }; int edge = 1417 + off, n = 0; string tag = "tuning " + coarse + "/" + below + " edge " + off;
                while (true) {
                    if (++n > 200) { Fail(tag + " no end"); break; }
                    NextStep s = Search.Next(sp, 0, 300, 0, coarse, below);
                    if (s.Kind == "DONE" || s.Kind == "SKIP") { Search.Apply(sp, s.Kind, s.Mhz, 0); break; }
                    if (s.Mhz < 1417 - below || s.Mhz % 15 != 0) Fail(tag + " tested " + s.Mhz);
                    if (sp.PassMhz > 0 && s.Mhz - sp.PassMhz > coarse) Fail(tag + " jump " + (s.Mhz - sp.PassMhz));
                    Search.Apply(sp, s.Kind, s.Mhz, 0); Search.Apply(sp, s.Mhz <= edge ? "PASS" : "FAIL", s.Mhz, s.Mhz <= edge ? 700 : 0);
                }
                int want = Math.Min(edge, 1417 + 300) / 15 * 15;
                if (edge >= 1417 - below + coarse && sp.StableMhz != want) Fail(tag + " found " + sp.StableMhz + ", want " + want);
                if (sp.StableMhz > edge) Fail(tag + " above the truth");
            }
        // the pause after a voltage jump really cools: their full load was 75 C, the old resume point 78 C
        if (CoolTrack.JumpGoal(78, 75) != 60 || CoolTrack.JumpGoal(65, 90) != 65 || CoolTrack.JumpGoal(78, 0) != 78 || CoolTrack.JumpGoal(78, 45) != 40) Fail("jump goal");
        // their memory journal: +600 passed 30 s, +800 gave a CUDA error, no confirm
        {
            string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            File.WriteAllLines(jp, new[] { "2026-12-19 16:06:41 BASE 0 0.0", "2026-12-19 16:07:12 BASE 0 177.0 6001 MHz core 1710 W=44.1", "2026-12-19 16:07:12 TEST 200 0.0", "2026-12-19 16:07:43 PASS 200 185.7 6201 MHz core 1710 W=45.7",
                "2026-12-19 16:07:43 TEST 400 0.0", "2026-12-19 16:08:14 PASS 400 191.9 6401 MHz core 1710 W=46.6", "2026-12-19 16:08:14 TEST 600 0.0", "2026-12-19 16:08:45 PASS 600 198.3 6601 MHz core 1710 W=47.8",
                "2026-12-19 16:08:45 TEST 800 0.0", "2026-12-19 16:08:52 STOP 800 0.0 could not set the offset", "2026-12-19 16:12:28 BASE 0 0.0", "2026-12-19 16:12:59 BASE 0 179.6 6001 MHz core 1710 W=44.4",
                "2026-12-19 16:12:59 TEST 800 0.0", "2026-12-19 16:13:00 FAIL 800 0.0 CUDA / driver error: CUDA error 700" });
            var j = new MemJournal(dir, false); var st = new MemState(); j.Replay(st, false);
            if (st.Best() != 600 || st.Confirmed() || st.Pick(0, 50) != 0 || st.Pick(600, 50) != 0 || st.Pick(200, 50) != 0) Fail("issue 3: an unconfirmed offset can be applied");
            if (!st.Detail.ContainsKey(800) || st.Detail[800].Why != "CUDA / driver error: CUDA error 700" || st.Watts[600] != 47.8) Fail("issue 3: reason / power not read");
            var n = MemScan.Next(st, 3000); if (n.Key != "TEST" || n.Value != 700) Fail("issue 3: next is " + n.Key + " " + n.Value);
            j.Write("STOP", 0, 0, "after the error: the memory test could not start again: x"); j.Write("OPTIONS", 0, 0, new MemTuning() + " vram=2560 of 4096 MB");
            var s2 = new MemState(); if (j.Replay(s2, true) != null || MemDump(s2) != MemDump(st) || j.OpenStep() != null) Fail("issue 3: STOP / OPTIONS lines changed the result");
            j.Write("CONFIRM", 600, 0, ""); j.Write("CONFIRMED", 600, 198.0, "6601 MHz core 1710 W=47.8 early=198.1 late=197.9 n=130 s=300 vram=2560 T=64 Tm=80 sw=14 bw=197.5-198.4");
            j.Replay(st, false); MemDetail d = st.Detail[600];
            if (!st.Confirmed() || st.Pick(0, 50) != 550 || st.Pick(0, 100) != 500 || st.Pick(400, 50) != 400 || st.Pick(800, 50) != 550) Fail("issue 3: confirmed pick");
            if (d.Checks != 130 || d.Seconds != 300 || d.VramMb != 2560 || d.MaxC != 64 || d.MaxMemC != 80 || d.Switches != 14 || d.Bandwidth != "197.5-198.4" || d.Why != null) Fail("issue 3: detail " + d.Text());
            if (d.Text() != "130 checks of 2.5 GB in 5 min, 14 clock switches, 197.5-198.4 GB/s, GPU max 64 \u00B0C, memory max 80 \u00B0C") Fail("issue 3: text " + d.Text());
            st.CapMhz = 400; if (st.Best() != 400 || st.Confirmed() || MemScan.Next(st, 400).Key != "CONFIRM" || MemScan.Next(st, 400).Value != 400) Fail("memory maximum: " + st.Best());
            j.Write("CONFIRM", 600, 0, ""); var s3 = new MemState(); j.Replay(s3, true);
            if (s3.FailMhz != 600 || s3.Confirmed() || s3.Detail[600].Why == null || s3.Detail[600].Checks != 0) Fail("issue 3: crash in the confirm");
            File.Delete(jp);
        }
        // a finished voltage at the ceiling stays finished when the stock curve reads one bin higher; a raised ceiling reopens it
        {
            Func<int, int, bool> room = (stock, ceil) => Smart.HasRoom(new ScanPoint { VoltageMv = 835, StockMhz = stock, PassMhz = 2655, ConfirmedMhz = 2655, StableMhz = 2655, State = "done" }, ceil);
            if (room(2205, 450) || room(2212, 450) || room(2220, 450) || !room(2205, 480) || !room(2205, 600)) Fail("room: one bin of drift");
        }
        // the GPU's lowest load voltage (RTX 5080: 800 mV at every clock of the 760 mV row): two clocks, then the right reason
        {
            Func<int, ScanPoint> pt = mv => new ScanPoint { VoltageMv = mv, StockMhz = 930 };
            // issue 4's pattern: the GPU jumps to its usual full-load voltage but idles far lower: the whole search runs, no minimum claimed
            foreach (int idle in new[] { 0, 620 })
            {
                Search.IdleMv = idle; var q = new ScanPoint { VoltageMv = 906, StockMhz = 1600 }; int t = 0; NextStep m;
                while ((m = Search.Next(q, 0, 450, 0)).Kind == "TEST" && t < 20) { t++; Search.Apply(q, "LIMIT", m.Mhz, 1075); }
                if (t < 5 || q.FloorMv != 0 || m.Kind != "SKIP" || !m.Note.Contains("1075 mV instead")) Fail("floor: issue 4, idle " + idle + ": " + t + " tests, " + m.Kind + " " + m.Note);
                // one step that holds the voltage and it goes on as usual
                q = new ScanPoint { VoltageMv = 906, StockMhz = 1600 }; Search.Apply(q, "LIMIT", 1605, 1075); Search.Apply(q, "LIMIT", 1545, 1075); Search.Apply(q, "PASS", 1485, 905); if (Search.Next(q, 0, 450, 0).Kind != "TEST") Fail("floor: issue 4 pass");
            }
            Search.IdleMv = 800;
            var sp = pt(760); int tests = 0; NextStep n;
            while ((n = Search.Next(sp, 0, 450, 0)).Kind == "TEST" && tests < 20) { tests++; Search.Apply(sp, "TEST", n.Mhz, 0); Search.Apply(sp, "LIMIT", n.Mhz, 800); }
            if (tests != 2 || n.Kind != "SKIP" || !n.Note.Contains("800 mV")) Fail("floor: " + tests + " tests, then " + n.Kind + " " + n.Note);
            // fine steps: 15 MHz apart proves nothing yet, 60 does
            sp = pt(760); tests = 0; while ((n = Search.Next(sp, 0, 450, 0, 15)).Kind == "TEST" && tests < 40) { tests++; Search.Apply(sp, "LIMIT", n.Mhz, 800); }
            if (tests != 5 || n.Kind != "SKIP") Fail("floor, fine steps: " + tests + " " + n.Kind);
            // the voltage comes down with the clock, a power limit in between, or a later pass: not the floor
            sp = pt(760); Search.Apply(sp, "LIMIT", 930, 840); Search.Apply(sp, "LIMIT", 870, 820); if (sp.FloorMv != 0 || Search.Next(sp, 0, 450, 0).Kind != "TEST") Fail("floor: falling voltage");
            sp = pt(760); Search.Apply(sp, "LIMIT", 930, 800); Search.Apply(sp, "LIMIT", 870, 0); if (sp.FloorMv != 0) Fail("floor: power limit");
            sp = pt(760); Search.Apply(sp, "LIMIT", 930, 800); Search.Apply(sp, "LIMIT", 870, 800); Search.Apply(sp, "PASS", 810, 765); if (sp.FloorMv != 0) Fail("floor: pass");
            // the same from the journal, with its old closing line
            string jp = Path.Combine(dir, "scan-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            File.WriteAllLines(jp, new[] { "2026-12-19 15:51:00 TEST 760 930", "2026-12-19 15:51:20 LIMIT 760 930 GPU ran at 800 mV instead of 760 mV", "2026-12-19 15:51:44 TEST 760 870", "2026-12-19 15:52:05 LIMIT 760 870 GPU ran at 800 mV instead of 760 mV",
                "2026-12-19 15:54:19 SKIP 760 0 could not be reached (power or heat limit)", "2026-12-19 15:55:00 TEST 785 1500", "2026-12-19 15:55:30 LIMIT 785 1500 GPU only reached 1400 MHz at 785 mV (held back by power limit)" });
            var pl = new List<ScanPoint> { pt(760), pt(785) }; new Journal(dir, false).Replay(pl, false);
            if (pl[0].FloorMv != 800 || pl[0].State != "limited" || pl[1].FloorMv != 0 || pl[1].HighMv != 0) Fail("floor from the journal: " + pl[0].FloorMv + " " + pl[0].State + " " + pl[1].HighMv);
            File.Delete(jp); Search.IdleMv = 0;
        }
        // RTX 5080, driver 621.24: the test ran at 14801, not 15001 MHz; every offset was applied but called "not reached"
        {
            string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            File.WriteAllLines(jp, new[] { "2026-12-19 13:34:32 BASE 0 0.0", "2026-12-19 13:35:05 BASE 0 807.1 14801 MHz core 2310 W=163.0 n=414 s=30 vram=12736 T=51 Tm=80 bw=714.7-809.3",
                "2026-12-19 13:35:05 TEST 200 0.0", "2026-12-19 13:35:35 LIMIT 200 805.8 memory ran 15001 MHz, not 15201 n=418 s=30", "2026-12-19 13:35:35 TEST 100 0.0", "2026-12-19 13:36:35 LIMIT 100 798.7 memory ran 14901 MHz, not 15101 n=818 s=60",
                "2026-12-19 13:36:35 TEST 50 0.0", "2026-12-19 13:37:35 LIMIT 50 796.7 memory ran 14851 MHz, not 15051 n=818 s=60", "2026-12-19 13:37:35 DONE 0 0.0 stock is best" });
            var j = new MemJournal(dir, false); var st = new MemState(); string m = j.Replay(st, true); var n = MemScan.Next(st, 2800);
            if (m != null || st.Done || st.LimitMhz != 0 || st.Result.Count != 0 || n.Key != "TEST" || n.Value != 200) Fail("gap: old journal gives " + MemDump(st) + " next " + n.Key + " " + n.Value);
            // a real limit (the driver ignored the offset) stays one
            File.WriteAllLines(jp, new[] { "2026-12-19 13:35:05 BASE 0 807.1 15001 MHz core 2310 W=163.0", "2026-12-19 13:35:05 TEST 200 0.0", "2026-12-19 13:35:35 LIMIT 200 805.8 memory ran 15001 MHz, not 15201",
                "2026-12-19 13:35:35 TEST 100 0.0", "2026-12-19 13:36:35 LIMIT 100 798.7 memory ran 15001 MHz, not 15101", "2026-12-19 13:36:35 TEST 50 0.0", "2026-12-19 13:37:35 LIMIT 50 796.7 memory ran 15001 MHz, not 15051", "2026-12-19 13:37:35 DONE 0 0.0 stock is best" });
            j.Replay(st, true); if (!st.Done || st.LimitMhz != 50) Fail("gap: a real limit was dropped " + MemDump(st));
            if (MemScan.GapOf(15001, 14801) != 200 || MemScan.GapOf(15001, 15001) != 0 || MemScan.GapOf(14001, 11001) != 0 || MemScan.GapOf(15001, 0) != 0 || MemScan.GapOf(15001, 15201) != 0) Fail("gap size");
            File.Delete(jp);
        }
        // an unfinished 0.3.7 scan (median speeds) continued with the 90th percentile: the old steps keep their gain over stock
        {
            string jp = Path.Combine(dir, "mem-journal.txt"); var j = new MemJournal(dir, false); var st = new MemState();
            var old = new List<string> { "2026-12-01 10:00:00 BASE 0 0.0", "2026-12-01 10:00:30 BASE 0 800.0 15001 MHz core 2310 W=160.0", "2026-12-01 10:00:30 TEST 200 0.0", "2026-12-01 10:01:00 PASS 200 808.0 15201 MHz core 2310 W=161.0" };
            File.WriteAllLines(jp, old.ToArray()); j.Replay(st, false); if (st.Best() != 200 || Math.Abs(st.Gbps[200] - 808) > 0.01) Fail("p90: old journal alone " + MemDump(st));
            old.Add("2026-12-19 10:00:00 BASE 0 0.0"); File.WriteAllLines(jp, old.ToArray()); j.Replay(st, false); if (Math.Abs(st.Gbps[200] - 808) > 0.01) Fail("p90: scaled by an opening line");
            old.Add("2026-12-19 10:00:30 BASE 0 808.0 15001 MHz core 2310 W=160.0 n=1 s=30 bw=1.0-2.0" + MemJournal.P90); File.WriteAllLines(jp, old.ToArray()); j.Replay(st, false);
            if (st.Best() != 200 || Math.Abs(st.Gbps[200] - 816.08) > 0.01) Fail("p90: gain over stock lost " + MemDump(st));
            old.Add("2026-12-20 10:00:30 BASE 0 820.0 15001 MHz core 2310 W=160.0" + MemJournal.P90); File.WriteAllLines(jp, old.ToArray()); j.Replay(st, false); if (Math.Abs(st.Gbps[200] - 816.08) > 0.01) Fail("p90: scaled twice");
            File.Delete(jp);
        }
        // options files: out-of-range numbers never make a bigger step or a shorter test than the defaults
        {
            var t = new MemTuning { StartMhz = 0, MaxMhz = -5, CoarseMhz = 900, FineMhz = 3, MarginMhz = 0, CoarseSeconds = 1, StepSeconds = 1, ConfirmSeconds = 1 }.Clamp();
            if (t.CoarseMhz != 200 || t.FineMhz != 25 || t.MarginMhz != 50 || t.StartMhz != 25 || t.MaxMhz != 0 || t.CoarseSeconds != 30 || t.StepSeconds != 60 || t.ConfirmSeconds != 300) Fail("memory options clamp " + t);
            var s = new ScanTuning { CoarseMhz = 500, MaxBelowMhz = 5000, StepSeconds = 1, ConfirmSeconds = 1 }.Clamp();
            if (s.CoarseMhz != 60 || s.MaxBelowMhz != 900 || s.StepSeconds != 30 || s.ConfirmSeconds != 120) Fail("scan options clamp " + s);
            if (new MemTuning().Clamp().ToString() != new MemTuning().ToString() || new ScanTuning().Clamp().ToString() != new ScanTuning().ToString()) Fail("the defaults are not inside their own ranges");
        }
        Console.WriteLine("issue 3 / 4 failures " + (bad - bad0));
    }
    static int Run(ScanPoint sp, int ceil, int edge, int limit, int confirmEdge, int hint, Journal j, string tag, bool checkSteps) {
        int steps = 0;
        while (true) {
            if (++steps > 300) { Fail(tag + " no convergence"); return steps; }
            NextStep n = Search.Next(sp, hint, ceil, 0);
            if (n.Kind == "DONE" || n.Kind == "SKIP") { if (j != null) j.Write(n.Kind, sp.VoltageMv, n.Mhz, n.Note); Search.Apply(sp, n.Kind, n.Mhz, 0); return steps; }
            int f = n.Mhz;
            if (f > sp.StockMhz + ceil) Fail(tag + " tested " + f + " above ceiling " + (sp.StockMhz + ceil));
            if (f % 15 != 0) Fail(tag + " off-bin " + f);
            if (checkSteps && n.Kind == "TEST" && sp.PassMhz > 0 && f > sp.PassMhz) {
                int above = sp.PassMhz - sp.StockMhz, jump = f - sp.PassMhz;
                if (above >= 300 && jump > 15) Fail(tag + " jump " + jump + " at +" + above);
                else if (above >= 150 && jump > 30) Fail(tag + " jump " + jump + " at +" + above);
                else if (jump > 60) Fail(tag + " jump " + jump);
            }
            if (j != null) j.Write(n.Kind, sp.VoltageMv, f, ""); Search.Apply(sp, n.Kind, f, 0);
            string r = limit > 0 && f >= limit ? "LIMIT" : f <= (n.Kind == "CONFIRM" ? confirmEdge : edge) ? "PASS" : "FAIL";
            if (j != null) j.Write(r, sp.VoltageMv, f, r == "PASS" ? "live " + sp.VoltageMv + " mV" : ""); 
            Search.Apply(sp, r, f, r == "PASS" ? sp.VoltageMv : 0);
        }
    }
    static string Dump(ScanPoint p) { return p.PassMhz + "/" + p.FailMhz + "/" + p.LimitMhz + "/" + p.ConfirmedMhz + "/" + p.StableMhz + "/" + p.State + "/" + p.LiveMv + "/c" + p.ColdMhz + (p.ColdReached ? "r" : "") + (p.ColdOldRule ? "w" : "") + "/h" + p.HotMhz + "/" + string.Join(",", p.Proofs.Select(q => q.Mv + ":" + q.Mhz)); }
    // The applied curve (Smart.Flatten): the pick is the top; BELOW it every point gets the clock the scan proved at
    // that real voltage or lower (minus the margin), never a guess, so a GPU with a lower power limit lands on a tuned
    // point instead of the stock one.
    static void CurveShape(string a0) {
        int bad0 = bad;
        var stock = new List<CurvePoint>();
        for (int mv = 600, slot = 0; mv <= 1100; mv += 5, slot++) { int f = 800 + (mv - 600) * 5; stock.Add(new CurvePoint { Slot = slot, VoltageMv = mv, FreqMhz = f, OffsetMhz = 0 }); }
        Func<int, int> stockAt = mv => 800 + (mv - 600) * 5;
        var plan = Plan(stock, 1010, 150, false);
        if (plan.Count != 7 || plan[0].VoltageMv != 860 || plan[6].VoltageMv != 1010) Fail("shape: plan " + plan.Count);
        if (Plan(stock, 1010, 200, false).Count != 9) Fail("shape: wider plan " + Plan(stock, 1010, 200, false).Count);
        // finer voltage steps: every normal point kept (same voltages = same journal rows), one real point between each pair
        {
            var fine = Plan(stock, 1010, 150, true);
            if (fine.Count != 13) Fail("fine: plan " + fine.Count);
            if (plan.Any(c => !fine.Any(f => f.VoltageMv == c.VoltageMv && f.Slot == c.Slot))) Fail("fine: lost a normal point");
            for (int i = 1; i < fine.Count; i++) if (fine[i].VoltageMv <= fine[i - 1].VoltageMv) Fail("fine: not sorted at " + i);
            if (fine[1].VoltageMv != 870) Fail("fine: midpoint of 860/885 is " + fine[1].VoltageMv + ", want 870 (tie goes low)");
            if (Plan(stock, 1010, 150, false).Count != 7) Fail("fine off changed the plan");
            // the real RTX 5070 Ti laptop curve: points 5-10 mV apart, unevenly
            var real = new List<CurvePoint>(); int sl = 0;
            foreach (int v in new[] { 785,790,795,800,810,815,820,825,835,840,845,850,860,865,870,875,885,890,895,900,910,915,920,925,935,940,945,950,960,965,970,975,985,990,995,1000,1010,1015 })
                real.Add(new CurvePoint { Slot = sl++, VoltageMv = v, FreqMhz = 2000 + v, OffsetMhz = 0 });
            var rc = Plan(real, 1010, 200, false); var rf = Plan(real, 1010, 200, true);
            if (rf.Count != rc.Count * 2 - 1) Fail("fine real: " + rc.Count + " -> " + rf.Count);
            for (int i = 1; i < rf.Count; i++) { int d = rf[i].VoltageMv - rf[i - 1].VoltageMv; if (d < 5 || d > 20) Fail("fine real: gap " + d + " mV at " + rf[i].VoltageMv); }
            Console.WriteLine("fine plan (real curve): " + string.Join(" ", rf.Select(q => q.VoltageMv.ToString()).ToArray()));
            // journal: a result at an in-between voltage is ignored when fine is off and back when it's on
            string jp = Path.Combine(a0, "scan-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            var jj = new Journal(a0, false); int midMv = rf[1].VoltageMv;
            jj.Write("TEST", midMv, 2800, ""); jj.Write("PASS", midMv, 2800, "live " + midMv + " mV 2800 MHz 97%");
            jj.Write("TEST", rc[0].VoltageMv, 2700, ""); jj.Write("PASS", rc[0].VoltageMv, 2700, "");
            var fullOff = Smart.PlanScan(real, 1010, Range(200, false)); jj.Replay(fullOff, false);
            var fullOn = Smart.PlanScan(real, 1010, Range(200, true)); jj.Replay(fullOn, false);
            var off = Smart.Visible(fullOff); var on = Smart.Visible(fullOn);
            if (on.Count != rf.Count) Fail("fine journal: on shows " + on.Count);
            // off: the normal rows + only the in-between row that holds a result (its proof must stay usable)
            if (off.Count != rc.Count + 1 || off[1].VoltageMv != midMv || off[1].PassMhz != 2800 || off[0].PassMhz != 2700) Fail("fine journal: off shows " + off.Count + " rows");
            if (off[1].Scheduled || off[1].Todo || !off[0].Scheduled) Fail("fine journal: the in-between row is still tested with fine off");
            if (Smart.Visible(Smart.PlanScan(real, 1010, Range(200, false))).Count != rc.Count) Fail("fine off, nothing scanned: extra rows");
            File.Delete(jp);
        }
        // proofs at REAL voltages (a row often runs a little off its planned voltage)
        plan[0].Proofs.Add(new Proof { Mv = 855, Mhz = 2640 });
        plan[2].Proofs.Add(new Proof { Mv = 905, Mhz = 2715 });
        plan[3].Proofs.Add(new Proof { Mv = 935, Mhz = 2910 });
        const int margin = 15;
        foreach (int[] pick in new[] { new[] { 935, 2895 }, new[] { 910, 2700 }, new[] { 860, 2625 }, new[] { 1010, 2895 } }) {
            int mv = pick[0], mhz = pick[1]; string tag = "shape " + mhz + "@" + mv;
            Dictionary<int, int> d = Smart.Flatten(stock, mv, mhz, plan, margin);
            if (d.Count != stock.Count) { Fail(tag + ": points " + d.Count); continue; }
            int prev = 0;
            foreach (CurvePoint p in stock) {
                int t = p.BaseMhz + d[p.Slot];
                int proven = Smart.ProvenAt(plan, p.VoltageMv);
                int want = p.VoltageMv >= mv ? mhz : Math.Min(mhz, Math.Max(p.BaseMhz, proven > 0 ? proven - margin : 0));
                if (t != want) Fail(tag + ": " + p.VoltageMv + " mV got " + t + " want " + want);
                if (t > mhz) Fail(tag + ": " + p.VoltageMv + " mV above the pick");
                if (p.VoltageMv < mv && t > p.BaseMhz && t > proven - margin) Fail(tag + ": " + p.VoltageMv + " mV raised past what was proven");
                if (t < prev) Fail(tag + ": curve goes down at " + p.VoltageMv + " mV");
                prev = t;
            }
        }
        // the case the shape exists for: max OC applied, card can only afford ~900 mV -> tuned clock, not stock
        Dictionary<int, int> oc = Smart.Flatten(stock, 935, 2895, plan, margin);
        Func<int, int> at = mv => { CurvePoint p = stock.First(q => q.VoltageMv == mv); return p.BaseMhz + oc[p.Slot]; };
        if (at(900) != 2625 || at(900) <= stockAt(900)) Fail("shape: 900 mV under max OC is " + at(900));
        if (at(910) != 2700) Fail("shape: 910 mV under max OC is " + at(910));
        if (at(850) != stockAt(850)) Fail("shape: 850 mV (nothing proven) is " + at(850));
        // safety margin: every point under the anchor moves down with it, never under stock
        foreach (int m in new[] { 30, 60 }) {
            Dictionary<int, int> dm = Smart.Flatten(stock, 935, 2895, plan, m);
            foreach (CurvePoint p in stock.Where(q => q.VoltageMv < 935)) {
                int proven = Smart.ProvenAt(plan, p.VoltageMv), t = p.BaseMhz + dm[p.Slot];
                int want = Math.Min(2895, Math.Max(p.BaseMhz, proven > 0 ? proven - m : 0));
                if (t != want) Fail("margin " + m + ": " + p.VoltageMv + " mV got " + t + " want " + want);
            }
        }
        if (Search.ClampMargin(0) != 15 || Search.ClampMargin(20) != 15 || Search.ClampMargin(23) != 30 || Search.ClampMargin(999) != Search.MaxMarginMhz) Fail("margin clamp");
        // SameSpeed: the voltage must have passed the usual clock plus the whole margin
        {
            var sp = new List<ScanPoint> { new ScanPoint { VoltageMv = 885, Slot = 1 }, new ScanPoint { VoltageMv = 910, Slot = 2 } };
            sp[0].Proofs.Add(new Proof { Mv = 885, Mhz = 2730 }); sp[1].Proofs.Add(new Proof { Mv = 910, Mhz = 2760 });
            Smart.Pick s15 = Smart.SameSpeed(sp, 2722, 15), s30 = Smart.SameSpeed(sp, 2722, 30), s60 = Smart.SameSpeed(sp, 2722, 60);
            if (s15 == null || s15.Mv != 910 || s15.Mhz != 2722) Fail("same speed m15: " + (s15 == null ? "none" : s15.Mv.ToString()));
            if (s30 == null || s30.Mv != 910 || s30.Mhz != 2722) Fail("same speed m30: " + (s30 == null ? "none" : s30.Mv.ToString()));
            if (s60 != null) Fail("same speed m60 should find nothing, got " + s60.Mv);
            Smart.Pick edge = Smart.SameSpeed(sp, 2715, 15); if (edge == null || edge.Mv != 885) Fail("same speed: exactly the margin is enough");
        }
        // what results are compared with: the heavy phase when it runs clearly slower, else the full one
        // {full mV, MHz, heavy mV, MHz, compared with mV, MHz}
        foreach (int[] c in new[] { new[] { 1020, 2715, 945, 2535, 945, 2535 }, new[] { 1020, 2715, 0, 0, 1020, 2715 }, new[] { 955, 2632, 950, 2620, 955, 2632 }, new[] { 955, 2632, 960, 2660, 955, 2632 },
                                    new[] { 1020, 2715, 0, 2535, 1020, 2715 }, new[] { 0, 0, 945, 2535, 0, 0 }, new[] { 1020, 2715, 1005, 2690, 1020, 2715 }, new[] { 1020, 2715, 1005, 2689, 1005, 2689 } })
        {
            var lines = new List<string> { "typical " + c[0] + " " + c[1] + " 2026-12-23T02:00:00", "phase Full " + c[1] + " " + c[0] + " 127.0 70 71 no_limit 99" };
            if (c[3] > 0) lines.Add("phase Heavy " + c[3] + " " + c[2] + " 140.0 75 76 power_limit 98");
            UsualLoad u = UsualLoad.Parse(lines);
            if (u.Mv != c[0] || u.Mhz != c[1] || u.RefMv != c[4] || u.RefMhz != c[5]) Fail("usual load " + string.Join("/", c) + ": " + u.RefMhz + " @ " + u.RefMv);
        }
        { UsualLoad u = UsualLoad.Parse(new[] { "typical 1020 2745 x", "phase Heavy 2512 935 140" }); if (u.RefMhz != 2512 || !u.HeavySlower) Fail("usual load: heavy"); u.FullProven = true; if (u.RefMhz != 2745 || u.RefMv != 1020 || !u.HeavySlower || u.HeavyCounts) Fail("usual load: full proven"); }
        { UsualLoad u = UsualLoad.Parse(null); if (u.RefMhz != 0 || u.RefMv != 0) Fail("usual load: no profile"); }
        // point editor (lower only): an entry caps its point and every point under it, never raises one, and is
        // ignored at or above the anchor
        {
            var low = new SortedDictionary<int, int> { { 905, 2500 }, { 880, 2900 }, { 950, 1000 } };
            Dictionary<int, int> d0 = Smart.Flatten(stock, 935, 2895, plan, margin), dl = Smart.Flatten(stock, 935, 2895, plan, margin, low);
            int prevL = 0;
            foreach (CurvePoint p in stock) {
                int t0 = p.BaseMhz + d0[p.Slot], tl = p.BaseMhz + dl[p.Slot];
                int want = p.VoltageMv >= 935 ? t0 : p.VoltageMv <= 905 ? Math.Min(t0, 2500) : t0;
                if (tl != want) Fail("lowered: " + p.VoltageMv + " mV got " + tl + " want " + want);
                if (tl > t0) Fail("lowered raised " + p.VoltageMv + " mV");
                if (tl < prevL) Fail("lowered: curve goes down at " + p.VoltageMv + " mV");
                prevL = tl;
            }
            if (!Smart.Flatten(stock, 935, 2895, plan, margin, new SortedDictionary<int, int>()).SequenceEqual(d0)) Fail("lowered: empty map changed the curve");
            // a hand-lowered point past the driver's offset limit is clamped, but needs no clock cap (it stays under the
            // flat clock); a flat clock far under the curve's top does need one
            // (the offset limit is set so the top of this curve still reaches 2895 MHz: only the lowered point is clamped)
            int s880 = stockAt(880), rmin = -(stock.Max(p => p.BaseMhz) - 2895 + 50);
            Dictionary<int, int> deep = Smart.Flatten(stock, 935, 2895, plan, margin, new SortedDictionary<int, int> { { 880, s880 + rmin - 100 } });
            if (!Smart.Clamp(deep, rmin, 1000)) Fail("cap: lowered point was not clamped");
            if (Smart.AboveFlat(stock, deep, 2895)) Fail("cap: a clamped point under the anchor asked for a cap");
            int top = stock.Max(p => p.BaseMhz), low2 = top - 500;
            Dictionary<int, int> far = Smart.Flatten(stock, 935, low2, plan, margin);
            if (!Smart.Clamp(far, -300, 1000) || !Smart.AboveFlat(stock, far, low2)) Fail("cap: flat clock 500 MHz under the top needs a cap");
        }
        Console.WriteLine("curve-shape failures " + (bad - bad0));
    }

    // Cold check at the end of the scan: journal kinds COLD (opens like a TEST), COLDOK / COLDNR (done), COLDNA (an old
    // warm-goal result: due once more), FAIL (reopen).
    static void Cold(string dir) {
        int bad0 = bad; const int mv = 900, stock = 2400;
        string jp = Path.Combine(dir, "scan-journal.txt");
        Func<Journal> fresh = () => { if (File.Exists(jp)) File.Delete(jp); return new Journal(dir, false); };
        Func<Journal, ScanPoint> replay = jj => { var rp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock }; jj.Replay(new List<ScanPoint> { rp }, false); return rp; };
        Action<Journal, ScanPoint, string, int> rec = (jj, sp, k, f) => { jj.Write(k, mv, f, ""); Search.Apply(sp, k, f, 0); };
        // 1: hot result, cold passes
        { Journal j = fresh(); var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          Run(sp, 300, stock + 150, 0, stock + 150, 0, j, "cold1", false);
          if (!sp.NeedsCold) Fail("cold1: finished point not due for cold check");
          int f = sp.StableMhz; rec(j, sp, "COLD", f); rec(j, sp, "COLDOK", f);
          if (sp.NeedsCold || sp.ColdMhz != f || !sp.ColdReached || sp.State != "done") Fail("cold1: after COLDOK " + Dump(sp));
          if (Dump(replay(j)) != Dump(sp)) Fail("cold1: replay " + Dump(replay(j)) + " vs " + Dump(sp)); }
        // 2: cold fails -> point reopened, searched again under the failed clock, then cold-checked again
        { Journal j = fresh(); var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          Run(sp, 300, stock + 150, 0, stock + 150, 0, j, "cold2", false);
          int f = sp.StableMhz; rec(j, sp, "COLD", f); rec(j, sp, "FAIL", f);
          if (sp.Finished || sp.StableMhz != 0 || sp.Proofs.Any(q => q.Mhz >= f)) Fail("cold2: not reopened " + Dump(sp));
          if (Smart.ProvenAt(new List<ScanPoint> { sp }, mv) >= f) Fail("cold2: failed clock still counts as proven");
          if (Dump(replay(j)) != Dump(sp)) Fail("cold2: replay after fail " + Dump(replay(j)) + " vs " + Dump(sp));
          Run(sp, 300, f - 30, 0, f - 30, 0, j, "cold2b", false);   // truly stable only 2 bins lower
          if (sp.State != "done" || sp.StableMhz >= f || sp.StableMhz != f - 30) Fail("cold2: re-search ended at " + Dump(sp));
          if (!sp.NeedsCold) Fail("cold2: re-searched point not due for cold check");
          rec(j, sp, "COLD", sp.StableMhz); rec(j, sp, "COLDOK", sp.StableMhz);
          if (sp.NeedsCold) Fail("cold2: still due");
          if (Dump(replay(j)) != Dump(sp)) Fail("cold2: final replay " + Dump(replay(j)) + " vs " + Dump(sp)); }
        // 3: crash during the cold burst -> found on restart as a FAIL, point reopened
        { Journal j = fresh(); var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          Run(sp, 300, stock + 150, 0, stock + 150, 0, j, "cold3", false);
          int f = sp.StableMhz; j.Write("COLD", mv, f, "");
          var rp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          string msg = j.Replay(new List<ScanPoint> { rp }, true);
          if (msg == null || msg.IndexOf("cold check") < 0) Fail("cold3: crash message " + msg);
          if (rp.Finished || rp.FailMhz != f || rp.StableMhz != 0) Fail("cold3: crash not a fail " + Dump(rp));
          if (j.Replay(new List<ScanPoint> { new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock } }, true) != null) Fail("cold3: crash reported twice"); }
        // 4: an old journal (no cold lines) loads as done + due; 5: not reached = done, not due, not "reached"
        { Journal j = fresh(); var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          Run(sp, 300, stock + 150, 0, stock + 150, 0, j, "cold4", false);
          ScanPoint old = replay(j);
          if (old.State != "done" || !old.NeedsCold || old.ColdMhz != 0) Fail("cold4: old journal " + Dump(old));
          rec(j, sp, "COLD", sp.StableMhz); rec(j, sp, "PAUSE", sp.StableMhz); rec(j, sp, "COLD", sp.StableMhz); rec(j, sp, "COLDNA", sp.StableMhz);
          // not reached under an older rule (COLDNA up to 0.3.3, COLDNR up to 0.3.9): due once more; not reached now (COLDNH): final
          if (!sp.NeedsCold || sp.ColdReached || sp.State != "done") Fail("cold5: COLDNA not due again " + Dump(sp));
          rec(j, sp, "COLD", sp.StableMhz); rec(j, sp, "COLDNR", sp.StableMhz);
          if (!sp.NeedsCold || sp.ColdReached || sp.State != "done") Fail("cold5: COLDNR not due again " + Dump(sp));
          if (Dump(replay(j)) != Dump(sp)) Fail("cold5: replay COLDNR " + Dump(replay(j)) + " vs " + Dump(sp));
          rec(j, sp, "COLD", sp.StableMhz); rec(j, sp, "COLDNH", sp.StableMhz);
          if (sp.NeedsCold || sp.ColdReached || sp.State != "done") Fail("cold5: COLDNH " + Dump(sp));
          if (Dump(replay(j)) != Dump(sp)) Fail("cold5: replay " + Dump(replay(j)) + " vs " + Dump(sp));
          // a later, higher result (raised ceiling) is due again
          rec(j, sp, "DONE", sp.StableMhz + 15);
          if (!sp.NeedsCold) Fail("cold5: higher result not due again"); }
        // 6: the clock the confirm really ran comes back from its PASS line, belongs to that result only, and odd values count as unknown
        foreach (int[] c in new[] { new[] { 1785, 1785 }, new[] { 1793, 1793 }, new[] { 1815, 1815 }, new[] { 1784, 1815 }, new[] { 1830, 1815 }, new[] { 0, 1815 } })
        { Journal j = fresh(); var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          j.Write("CONFIRM", mv, 1815, ""); Search.Apply(sp, "CONFIRM", 1815, 0);
          j.Write("PASS", mv, 1815, "live 895 mV " + c[0] + " MHz 99%"); Search.Apply(sp, "PASS", 1815, 895, c[0]);
          rec(j, sp, "DONE", 1815);
          if (Dump(replay(j)) != Dump(sp)) Fail("cold6: replay " + Dump(replay(j)) + " vs " + Dump(sp));
          if (Search.ColdNeedMhz(sp) != c[1] || Search.ColdNeedMhz(replay(j)) != c[1]) Fail("cold6: ran " + c[0] + " -> need " + Search.ColdNeedMhz(sp) + ", want " + c[1]);
          sp.StableMhz = 1800; if (Search.ColdNeedMhz(sp) != 1800) Fail("cold6: hot clock of another result used"); }
        // 7: verdict: {clock, highest seen, s at the full clock, s at the hot clock, last try, pass}
        foreach (double[] c in new[] { new double[] { 1815, 1815, 8, 20, 0, 1 }, new double[] { 1815, 1792, 0, 20, 0, 1 }, new double[] { 1815, 1792, 0, 7.5, 0, 0 },
                                       new double[] { 1815, 1792, 0, 7.5, 1, 0 }, new double[] { 1815, 1807, 3, 20, 0, 0 }, new double[] { 1815, 1807, 3, 20, 1, 1 },
                                       new double[] { 1815, 1807, 7.5, 7.5, 1, 0 }, new double[] { 2595, 2475, 0, 0, 1, 0 } })
            if (Search.ColdPassed((int)c[0], (int)c[1], c[2], c[3], c[4] > 0) != (c[5] > 0)) Fail("cold7: " + string.Join("/", c));
        // test load share: {W with no heavy load, W more at the most, power limit, clock noise MHz, start C, least share, most share, least median W}
        // the clock falls 8 MHz per W over the limit, one bin (15) with the heavy load; f = 2000, 1980 counts as 20 under
        foreach (double[] c in new[] { new double[] { 70, 45, 140, 0, 60, 1, 1, 112 }, new double[] { 70, 45, 140, 8, 60, 0.6, 1, 95 }, new double[] { 110, 60, 140, 0, 60, 0.2, 0.8, 125 },
                                       new double[] { 139, 60, 140, 0, 60, 0, 0.1, 135 }, new double[] { 70, 45, 0, 0, 60, 1, 1, 112 }, new double[] { 70, 45, 140, 0, 86, 0, 0.1, 69 } })
        {
            var lf = new LoadFill(); lf.NewStep(1970); var rnd = new Random(5); var fs = new List<double>(); var ws = new List<double>(); var ms = new List<int>();
            for (int i = 0; i < 240; i++)
            {
                double w = c[0] + c[1] * lf.Fill, over = c[2] > 0 ? Math.Max(0, w - c[2]) : 0;
                var s = new Sample { PowerW = w - over, PowerLimitW = c[2], TempC = (int)c[4], CoreMhz = (int)(1995 - 15 * lf.Fill - 8 * over + (rnd.NextDouble() * 2 - 1) * c[3]) };
                if (i >= 40) { fs.Add(lf.Fill); ws.Add(s.PowerW); ms.Add(s.CoreMhz); }
                lf.Tick(s, 87);
            }
            double mf = Profile.MedianD(fs), mw = Profile.MedianD(ws);
            if (mf < c[5] - 0.001 || mf > c[6] + 0.001 || mw < c[7] || Profile.Median(ms) < 1970) Fail("loadfill " + string.Join("/", c) + ": share " + mf + ", " + mw + " W, " + Profile.Median(ms) + " MHz");
            for (double x = -1; x <= 1; x += 0.05) { typeof(LoadFill).GetProperty("Fill").SetValue(lf, x, null); if (Math.Max(lf.Draw, lf.CheckDuty) < 0.999 || lf.Light != (x < 0) || lf.CheckDuty < LoadFill.CheckShare - 0.001) Fail("loadfill: a gap or no check at " + x); }
        }
        // a step that begins with too much load for its clock (a 140 W laptop, 2026-12-22): {W light, W more, power limit, noise, share the
        // last step left, reached at the end 1/0}. As RunStep: a StartOver begins the 30 s and the readings again.
        foreach (double[] c in new[] { new double[] { 110, 60, 140, 0, 1, 1 }, new double[] { 110, 60, 140, 6, 1, 1 }, new double[] { 135, 60, 140, 0, 1, 1 }, new double[] { 110, 60, 140, 0, 0.4, 1 },
                                       new double[] { 125, 60, 140, 0, 0.5, 1 }, new double[] { 190, 60, 140, 0, 1, 1 }, new double[] { 190, 60, 140, 0, 0, 1 }, new double[] { 190, 60, 140, 0, -1, 1 },   // only the light shader fits
                                       new double[] { 260, 60, 140, 0, 1, 0 }, new double[] { 260, 60, 140, 0, -1, 0 }, new double[] { 70, 45, 140, 0, 1, 1 }, new double[] { 70, 45, 140, 0, -1, 1 } })
        {
            var lf = new LoadFill(); typeof(LoadFill).GetProperty("Fill").SetValue(lf, c[4], null); lf.NewStep(1970);
            var rnd = new Random(7); var ms = new List<int>(); var ws = new List<double>(); int from = 0, i = 0, again = 0;
            for (; i - from < 60 && i < 1000; i++)
            {
                double w = c[0] + c[1] * lf.Fill, over = Math.Max(0, w - c[2]);
                var s = new Sample { PowerW = w - over, PowerLimitW = c[2], TempC = 60, CoreMhz = (int)(1995 - 15 * lf.Fill - 8 * over + (rnd.NextDouble() * 2 - 1) * c[3]) };
                if (i - from >= 8) { ms.Add(s.CoreMhz); ws.Add(s.PowerW); }
                if (lf.Tick(s, 87) && lf.StartOver) { again++; from = i; ms.Clear(); ws.Clear(); }
            }
            bool got = Profile.Median(ms) >= 1970;
            if (got != (c[5] > 0) || again > 7 || i > 130 || got && c[0] > 100 && Profile.MedianD(ws) < 120) Fail("loadfill start " + string.Join("/", c) + ": " + Profile.Median(ms) + " MHz, " + Profile.MedianD(ws) + " W, " + again + " restarts, " + i / 2 + " s");
        }
        // the heavier end of a confirm run: the step's own share is back afterwards; the cold check's burst starts light only
        { var lf = new LoadFill(); lf.Reset(1970, -0.4); if (Math.Abs(lf.Fill + 0.4) > 0.001 || !lf.Light) Fail("loadfill cold: starts at " + lf.Fill);
          lf.Heavier(0); if (lf.Fill != 0 || lf.CheckDuty < 0.999) Fail("loadfill heavier: not the check alone"); lf.Heavier(3); if (lf.Fill != 1) Fail("loadfill heavier: " + lf.Fill);
          lf.Back(); if (Math.Abs(lf.Fill + 0.4) > 0.001) Fail("loadfill back: " + lf.Fill); lf.Back(); if (Math.Abs(lf.Fill + 0.4) > 0.001) Fail("loadfill back twice: " + lf.Fill);
          lf.Heavier(1); lf.NewStep(1970); if (Math.Abs(lf.Fill + 0.5) > 0.001) Fail("loadfill: a step after a failed heavier end starts at " + lf.Fill);
          lf.Reset(1970, 0.3); if (lf.Fill != 0) Fail("loadfill cold: a heavy share kept"); lf.Heavier(1); lf.Reset(); lf.Back(); if (lf.Fill != 0) Fail("loadfill: reset kept a share"); }
        // the confirm run's share comes back from the journal, a short test's doesn't
        { string sd = Path.Combine(Path.GetTempPath(), "gcl-share-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(sd);
          try
          {
              var j = new Journal(sd, false); j.Write("CONFIRM", 960, 2925, ""); j.Write("PASS", 960, 2925, "live 960 mV 2910 MHz 99% 137 W light 40%"); j.Write("DONE", 960, 2925, "confirmed");
              j.Write("CONFIRM", 860, 2505, ""); j.Write("PASS", 860, 2505, "live 855 mV 2482 MHz 99% 106 W heavy 25%"); j.Write("CONFIRM", 885, 2505, ""); j.Write("PASS", 885, 2505, "live 880 mV 2482 MHz 99%"); j.Write("TEST", 910, 2505, ""); j.Write("PASS", 910, 2505, "live 905 mV 2482 MHz 99% 106 W light 25%");
              var ps = new List<ScanPoint> { new ScanPoint { VoltageMv = 860, StockMhz = 2295 }, new ScanPoint { VoltageMv = 885, StockMhz = 2385 }, new ScanPoint { VoltageMv = 910, StockMhz = 2467 }, new ScanPoint { VoltageMv = 960, StockMhz = 2587 } };
              j.Replay(ps, false); string got = string.Join(" ", ps.Select(p => p.LoadShare.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).ToArray());
              if (got != "0.25 0.00 0.00 -0.40") Fail("journal share: " + got);
          }
          finally { Directory.Delete(sd, true); } }
        // game clocks: written, read back, outdated by a newer result; a crash with a finished curve on the GPU counts against its row
        { string gd = Path.Combine(Path.GetTempPath(), "gcl-game-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(gd);
          try
          {
              var j = new Journal(gd, false); var g = new GameClocks { LightMhz = 2707, LightMv = 915, LightW = 120, HeavyMhz = 2647, HeavyMv = 895, HeavyW = 136 };
              Func<List<ScanPoint>> rows = () => new List<ScanPoint> { new ScanPoint { VoltageMv = 885, StockMhz = 2385 }, new ScanPoint { VoltageMv = 910, StockMhz = 2467 }, new ScanPoint { VoltageMv = 960, StockMhz = 2587 } };
              foreach (int[] r in new[] { new[] { 885, 2730 }, new[] { 910, 2805 }, new[] { 960, 2925 } })
              { j.Write("CONFIRM", r[0], r[1], ""); j.Write("PASS", r[0], r[1], "live " + r[0] + " mV " + r[1] + " MHz 99% 118 W light 10%"); j.Write("DONE", r[0], r[1], "confirmed"); j.Write("COLD", r[0], r[1], ""); j.Write("COLDOK", r[0], r[1], "x"); }
              var u = new UsualLoad { Mv = 1020, Mhz = 2745, HeavyMv = 935, HeavyMhz = 2512 }; var ps = rows(); j.Replay(ps, false); Smart.Pick[] k = Smart.Picks(ps, u, 15);
              if (k[0] == null || k[0].Mhz != 2745 || k[0].Mv != 910 || k[2].Mhz != 2910) Fail("game: picks");
              if (Smart.ProofRow(ps, k[0]).VoltageMv != 910 || Smart.ProofRow(ps, k[2]).VoltageMv != 960) Fail("game: the row a pick stands on");
              if (GameClocks.Missing(k, j.Games(), 15, 2745).Count != 4 || GameClocks.Missing(new Smart.Pick[3], j.Games(), 15, 2745).Count != 0) Fail("game: what is missing at first");
              j.Write("GAME", 0, 0, g.Note(null, 15, 2745)); j.Write("RUN", 910, 2745, "x"); if (j.OpenStep() == null) Fail("game: an open run is not seen"); j.Write("GAME", 910, 2745, g.Note(k[0], 15, 2745)); if (j.OpenStep() != null) Fail("game: a finished run is still open");
              Dictionary<string, GameClocks> d = j.Games(); GameClocks b; var miss = GameClocks.Missing(k, d, 15, 2745);
              if (d.Count != 2 || !d.TryGetValue(GameClocks.Key(k[0], 15, 2745), out b) || b.Note(k[0], 15, 2745) != g.Note(k[0], 15, 2745)) Fail("game: not read back");
              if (miss.Count != 2 || miss.Contains(null) || GameClocks.Missing(k, d, 30, 2745).Count != 3 || GameClocks.Missing(k, d, 15, 2512).Count != 4) Fail("game: missing after two: " + miss.Count);
              ps = rows(); if (j.Replay(ps, true) != null || ps.Any(p => p.State != "done" || p.ColdDue)) Fail("game: the lines changed a finished result");
              j.Write("DONE", 960, 2925, "confirmed"); if (j.Games().Count != 2) Fail("game: the same result once more outdates them"); j.Write("DONE", 960, 2940, "confirmed"); if (j.Games().Count != 1) Fail("game: a new result doesn't outdate them"); j.Write("DONE", 960, 2925, "confirmed");
              j.Write("RUN", 910, 2745, "x"); ps = rows(); string m = j.Replay(ps, true);   // the PC froze here
              if (m == null || !m.Contains("finished curve") || !ps[1].Todo || ps[1].FailMhz != 2745 || ps[0].State != "done" || Smart.ProvenAt(ps, 910) != 2730) Fail("game: a crash in a run: " + m);
              if (j.Games().Count != 1) Fail("game: old curves kept after a fail"); j.Write("RESET", 0, 0, ""); if (j.Games().Count != 0) Fail("game: kept after start over");
          }
          finally { Directory.Delete(gd, true); } }
        // cool-down goal: coolest seen lately + 2, or profile idle + 1 if cooler; floor 40, cap resume; neither = 50
        foreach (int[] c in new[] { new[] { 46, 0, 65, 47 }, new[] { 46, 40, 65, 42 }, new[] { 0, 40, 65, 42 }, new[] { 46, 50, 65, 47 },
                                    new[] { 55, 40, 65, 42 }, new[] { 0, 0, 65, 50 }, new[] { 36, 0, 65, 40 }, new[] { 70, 0, 65, 65 }, new[] { 0, 0, 45, 45 } })
            if (CoolTrack.Goal(c[0], c[1], c[2]) != c[3]) Fail("coldgoal: idle " + c[0] + " seen " + c[1] + " resume " + c[2] + " -> " + CoolTrack.Goal(c[0], c[1], c[2]) + ", want " + c[3]);
        { CoolTrack.Clear(); DateTime t0 = new DateTime(2026, 7, 1, 8, 0, 0);
          if (CoolTrack.Coolest(t0) != 0) Fail("cooltrack: empty");
          CoolTrack.Note(50, t0); CoolTrack.Note(42, t0.AddMinutes(1)); CoolTrack.Note(0, t0.AddMinutes(2)); CoolTrack.Note(61, t0.AddMinutes(40));
          if (CoolTrack.Coolest(t0.AddMinutes(41)) != 42) Fail("cooltrack: coolest " + CoolTrack.Coolest(t0.AddMinutes(41)));
          if (CoolTrack.Coolest(t0.AddHours(2.9)) != 42) Fail("cooltrack: 2.9 h " + CoolTrack.Coolest(t0.AddHours(2.9)));
          if (CoolTrack.Coolest(t0.AddHours(3.2)) != 61) Fail("cooltrack: morning not aged out " + CoolTrack.Coolest(t0.AddHours(3.2)));
          if (CoolTrack.Coolest(t0.AddHours(5)) != 0) Fail("cooltrack: all aged out " + CoolTrack.Coolest(t0.AddHours(5)));
          CoolTrack.Note(48, t0.AddHours(5)); if (CoolTrack.Coolest(t0.AddHours(5)) != 48) Fail("cooltrack: new day");
          CoolTrack.Clear(); }
        Console.WriteLine("cold-check failures " + (bad - bad0));
    }

    // Memory scan search (MemScan.Next + MemJournal.Apply/Replay) against modeled memory: errors from 'edge' up,
    // bandwidth rising with the clock up to 'peak', then falling (the memory repeating bad transfers), and a confirm that
    // fails 'confDrop' MHz below the edge (a longer run finds what a short one missed).
    // 0.3.7 (audit 2026-12-19): a FAIL at a higher voltage against a pass at a lower one, the journals' open step as the
    // startup reapply reads it, and the lab window's guard signal.
    static void Refute(string dir) {
        int bad0 = bad;
        var curve = new List<CurvePoint>();
        for (int i = 0; i < 9; i++) curve.Add(new CurvePoint { Slot = i, VoltageMv = 800 + 25 * i, FreqMhz = 2400 + 60 * i, OffsetMhz = 0 });
        Func<List<ScanPoint>> fresh = () => Plan(curve, 1000, 200, false);
        Func<List<ScanPoint>, int, ScanPoint> row = (pl, mv) => pl.First(p => p.VoltageMv == mv);
        Action<ScanPoint, int, int> confirm = (sp, mhz, live) => { Search.Apply(sp, "CONFIRM", mhz, 0); Search.Apply(sp, "PASS", mhz, live); Search.Apply(sp, "DONE", mhz, 0); };
        Action<ScanPoint, int> fail = (sp, mhz) => { Search.Apply(sp, "TEST", mhz, 0); Search.Apply(sp, "FAIL", mhz, 0); };
        CurvePoint c875 = curve.First(p => p.VoltageMv == 875);
        // 1: the audit's case. 850 mV confirms 2700; 875 mV fails 2700, 2670, 2655 and ends at 2640.
        {
            var pl = fresh(); ScanPoint a = row(pl, 850), b = row(pl, 875);
            confirm(a, 2700, 850);
            if (Smart.ProvenAt(pl, 875) != 2700) Fail("refute1: setup " + Smart.ProvenAt(pl, 875));
            Run(b, 300, 2640, 0, 2640, a.StableMhz, null, "refute1", false);
            if (b.StableMhz != 2640 || b.FailMhz != 2655) Fail("refute1: 875 mV ended " + Dump(b));
            if (Smart.ProvenAt(pl, 875) != 2640) Fail("refute1: proven at 875 mV is " + Smart.ProvenAt(pl, 875) + ", want its own 2640");
            if (Smart.ProvenAt(pl, 850) != 0) Fail("refute1: the refuted 850 mV pass still counts: " + Smart.ProvenAt(pl, 850));
            if (Smart.IsTested(pl, 875, 2700) || Smart.IsTested(pl, 850, 2700) || Smart.IsTested(pl, 1000, 2700)) Fail("refute1: 2700 still TESTED");
            if (!Smart.IsTested(pl, 875, 2640) || !Smart.IsTested(pl, 1000, 2640)) Fail("refute1: 2640 not tested");
            Dictionary<int, int> d = Smart.Flatten(curve, 950, 2850, pl, 15);
            if (c875.BaseMhz + d[c875.Slot] != 2625) Fail("refute1: Flatten gives the 875 mV point " + (c875.BaseMhz + d[c875.Slot]) + ", want 2640 - 15");
            foreach (Smart.Pick k in new[] { Smart.MaxOc(pl, 15), Smart.BestEfficiency(pl, 15) })
                if (k == null || k.Mhz != 2625 || k.Mv != 875) Fail("refute1: pick " + (k == null ? "none" : k.Mhz + "@" + k.Mv));
            if (a.StableMhz != 2700 || a.ProofList.Length != 1) Fail("refute1: the 850 mV row itself was changed: " + Dump(a));   // only read differently
        }
        // 2: what does NOT refute a pass
        {
            var pl = fresh(); confirm(row(pl, 850), 2700, 850);
            Search.Apply(row(pl, 875), "TEST", 2700, 0); Search.Apply(row(pl, 875), "LIMIT", 2700, 0);   // not reached is no instability
            if (Smart.ProvenAt(pl, 875) != 2700) Fail("refute2: a LIMIT refuted a pass");
            pl = fresh(); confirm(row(pl, 850), 2700, 850); fail(row(pl, 875), 2715);                     // a higher clock failed
            if (Smart.ProvenAt(pl, 875) != 2700) Fail("refute2: a fail at a higher clock refuted a pass");
            pl = fresh(); confirm(row(pl, 875), 2700, 875); fail(row(pl, 850), 2600);                     // a fail at a LOWER voltage
            if (Smart.ProvenAt(pl, 875) != 2700 || Smart.ProvenAt(pl, 850) != 0) Fail("refute2: a fail at a lower voltage refuted a pass above it");
            pl = fresh(); confirm(row(pl, 850), 2700, 880); fail(row(pl, 875), 2700);                     // the pass really ran at 880 mV, above the failing row
            if (Smart.ProvenAt(pl, 900) != 2700 || Smart.ProvenAt(pl, 875) != 0) Fail("refute2: live voltage above the failing row");
            pl = fresh(); confirm(row(pl, 825), 2580, 825); confirm(row(pl, 850), 2700, 850); fail(row(pl, 875), 2700);   // lower passes stay
            if (Smart.ProvenAt(pl, 875) != 2580 || Smart.ProvenAt(pl, 850) != 2580) Fail("refute2: the pass under the failed clock was lost: " + Smart.ProvenAt(pl, 875));
        }
        // 3: a cold-check FAIL refutes the same way
        {
            var pl = fresh(); ScanPoint a = row(pl, 850), b = row(pl, 875);
            confirm(a, 2700, 850); confirm(b, 2700, 875);
            Search.Apply(b, "COLD", 2700, 0); Search.Apply(b, "FAIL", 2700, 0);
            if (Smart.ProvenAt(pl, 1000) != 0) Fail("refute3: cold fail at 875 mV left " + Smart.ProvenAt(pl, 1000));
        }
        // 4: whatever the results are (also ones that contradict each other): no voltage is ever given a clock that failed
        //    at it, by the proofs or by the curve Apply builds
        var rnd = new Random(19);
        for (int t = 0; t < 4000; t++) {
            var pl = fresh(); int hint = 0;
            foreach (ScanPoint sp in pl) {
                if (rnd.Next(5) == 0) continue;   // not scanned
                int edge = sp.StockMhz + rnd.Next(-90, 330);   // NOT rising with voltage: forces contradictions
                Run(sp, 300, edge, 0, edge - 15 * rnd.Next(0, 3), hint, null, "refute4", false);
                if (sp.State == "done") hint = Math.Max(hint, sp.StableMhz);
            }
            foreach (ScanPoint q in pl.Where(x => x.FailMhz > 0)) {
                int pv = Smart.ProvenAt(pl, q.VoltageMv);
                if (pv >= q.FailMhz) { Fail("refute4: " + q.VoltageMv + " mV proven " + pv + " but " + q.FailMhz + " failed there"); break; }
            }
            int amv = 800 + 25 * rnd.Next(0, 9), amhz = 2400 + 15 * rnd.Next(0, 60), margin = 15 * rnd.Next(1, 4);
            Dictionary<int, int> d = Smart.Flatten(curve, amv, amhz, pl, margin);
            foreach (CurvePoint p in curve.Where(x => x.VoltageMv < amv)) {
                int got = p.BaseMhz + d[p.Slot];
                ScanPoint q = pl.FirstOrDefault(x => x.VoltageMv == p.VoltageMv);
                if (got > p.BaseMhz && got > Smart.ProvenAt(pl, p.VoltageMv)) { Fail("refute4: curve gives " + p.VoltageMv + " mV an unproven " + got); break; }
                if (q != null && q.FailMhz > 0 && got > p.BaseMhz && got >= q.FailMhz) { Fail("refute4: curve gives " + p.VoltageMv + " mV " + got + ", failed there at " + q.FailMhz); break; }
            }
        }
        // 5: the open step of the scan journal, as the startup reapply reads it (never written, same reading as Replay)
        {
            const int mv = 900; string jp = Path.Combine(dir, "scan-journal.txt");
            Func<Journal> newJ = () => { if (File.Exists(jp)) File.Delete(jp); return new Journal(dir, false); };
            Func<Journal, bool> pending = jj => { var rp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = 2400 }; jj.Replay(new List<ScanPoint> { rp }, false); return rp.Pending != null; };
            Journal j = newJ();
            if (j.OpenStep() != null) Fail("open5: no journal file");
            foreach (string kind in new[] { "TEST", "CONFIRM", "COLD" }) {
                j = newJ(); j.Write("TEST", mv, 2500, ""); j.Write("PASS", mv, 2500, "live 900 mV");
                if (j.OpenStep() != null) Fail("open5: closed journal reads open");
                j.Write(kind, mv, 2550, "");
                string o = j.OpenStep();
                if (o == null || !o.EndsWith(" " + kind + " " + mv + " 2550") || !pending(j)) Fail("open5: " + kind + " not open: " + o);
                j.Write("WARMUP", 0, 2400, "took 20 s");   // written inside a step: still open
                if (j.OpenStep() != o) Fail("open5: WARMUP closed the " + kind);
                long len = new FileInfo(jp).Length;
                foreach (string end in new[] { "PASS", "FAIL", "LIMIT", "STOP", "PAUSE", "COLDOK", "RESET" }) {
                    File.AppendAllText(jp, "2026-12-19 03:00:00 " + end + " " + mv + " 2550\r\n");
                    if (j.OpenStep() != null || pending(j)) Fail("open5: " + end + " left the " + kind + " open");
                    using (var fs = new FileStream(jp, FileMode.Open)) fs.SetLength(len);
                }
                if (new FileInfo(jp).Length != len || j.OpenStep() != o) Fail("open5: reading changed the journal");
            }
            j = newJ(); j.Write("TEST", mv, 2500, ""); j.Write("PASS", mv, 2500, "");
            File.AppendAllText(jp, "2026-12-19 03:00:00 TEST 900 26");   // cut off mid-write: counts for nothing
            if (j.OpenStep() != null) Fail("open5: a cut-off line reads as an open step");
            j = newJ(); j.Write("TEST", mv, 2550, "");
            if (j.OpenStep() == null || j.Replay(new List<ScanPoint> { new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = 2400 } }, true) == null || j.OpenStep() != null) Fail("open5: crash resolve and OpenStep disagree");
            File.Delete(jp);
        }
        // 6: the memory journal's open step
        {
            string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            var j = new MemJournal(dir, false);
            Func<bool> pending = () => { var st = new MemState(); j.Replay(st, false); return st.Pending != null; };
            if (j.OpenStep() != null) Fail("open6: no file");
            j.Write("BASE", 0, 0, ""); if (j.OpenStep() == null || !pending()) Fail("open6: BASE start not open");
            j.Write("BASE", 0, 500, ""); if (j.OpenStep() != null || pending()) Fail("open6: BASE result left open");
            j.Write("TEST", 200, 0, ""); string o = j.OpenStep(); if (o == null || !o.Contains(" TEST 200 ") || !pending()) Fail("open6: TEST not open: " + o);
            j.Write("PASS", 200, 507, ""); if (j.OpenStep() != null) Fail("open6: PASS left open");
            j.Write("CONFIRM", 200, 0, ""); if (j.OpenStep() == null) Fail("open6: CONFIRM not open");
            j.Write("STOP", 0, 0, ""); if (j.OpenStep() != null || pending()) Fail("open6: STOP left open");
            j.Write("TEST", 400, 0, ""); j.Write("RESET", 0, 0, ""); if (j.OpenStep() != null || pending()) Fail("open6: RESET left open");
            File.Delete(jp);
        }
        // 7: the guard signal: seen while a handle is open, gone when it is closed (a dead process closes it too)
        {
            string name = @"Local\GpuCurveLab.Guard.Sim-" + Guid.NewGuid().ToString("N");
            if (GuardSignal.Exists(name)) Fail("guard7: seen before it exists");
            using (new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, name))
                if (!GuardSignal.Exists(name)) Fail("guard7: not seen while held");
            if (GuardSignal.Exists(name)) Fail("guard7: still seen after it was closed");
        }
        Console.WriteLine("refuted-pass / open-step / guard failures " + (bad - bad0));
    }
    static string MemDump(MemState s) { return s.BaseGbps.ToString("F1") + "/" + s.PassMhz + "/" + s.FailMhz + "/" + s.SlowMhz + "/" + s.LimitMhz + "/" + s.ConfirmedMhz + "/" + s.Done + "/" + string.Join(",", s.Result.Select(kv => kv.Key + kv.Value).ToArray()) + "/s:" + string.Join(",", s.SessionGbps.Select(kv => kv.Key + "=" + kv.Value.ToString("F1")).ToArray()); }
    static int memCoarse, memFine;
    // Crash mid-write: a journal's last line without its line break is cut off and must count for nothing (audit F-01).
    static void Truncated(string dir) {
        int bad0 = bad; const int mv = 900, stock = 2400;
        string jp = Path.Combine(dir, "scan-journal.txt");
        Func<Journal> fresh = () => { if (File.Exists(jp)) File.Delete(jp); return new Journal(dir, false); };
        Func<Journal, bool, ScanPoint> replay = (jj, crash) => { var rp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock }; jj.Replay(new List<ScanPoint> { rp }, crash); return rp; };
        Action<string> cut = t => File.AppendAllText(jp, t);   // no line break: what a freeze mid-write leaves
        // 1: a cut "PASS ... live 885" after a CONFIRM must not become a proof at 8 mV
        { Journal j = fresh(); var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          Run(sp, 300, stock + 150, 0, stock + 150, 0, j, "trunc1", false);
          j.Write("CONFIRM", mv, stock + 15, "");
          cut("2026-12-18 01:14:55 PASS " + mv + " " + (stock + 15) + " live 8");
          ScanPoint r = replay(j, false);
          if (r.Proofs.Any(q => q.Mv < Journal.MinLiveMv)) Fail("trunc1: cut line made a proof " + Dump(r));
          // the next entry goes on its own line: the cut text stays apart and still counts for nothing
          j.Write("STOP", mv, stock + 15, "");
          string[] lines = File.ReadAllLines(jp);
          if (lines.Any(l => l.Contains("live 8"))) Fail("trunc1: cut text still in the journal");
          if (!File.Exists(jp + ".cut.txt") || !File.ReadAllText(jp + ".cut.txt").Contains("live 8")) Fail("trunc1: cut text not kept aside");
          if (!lines[lines.Length - 1].Contains(" STOP ") || !lines[lines.Length - 1].StartsWith("20")) Fail("trunc1: next entry glued: " + lines[lines.Length - 1]);
          r = replay(j, false);
          // the same journal without the cut text gives the same state
          string sub = Path.Combine(dir, "clean"); Directory.CreateDirectory(sub);
          File.WriteAllLines(Path.Combine(sub, "scan-journal.txt"), lines.Where(l => !l.Contains("live 8")).ToArray());
          string want = Dump(replay(new Journal(sub, false), false));
          if (Dump(r) != want) Fail("trunc1: replay " + Dump(r) + " vs " + want); }
        // 2: a cut "TEST 900 27" is no open step: restart must not write FAIL 27
        { Journal j = fresh(); var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          Run(sp, 300, stock + 150, 0, stock + 150, 0, j, "trunc2", false);
          string want = Dump(sp);
          cut("2026-12-18 01:14:55 TEST " + mv + " 27");
          var rp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
          string msg = j.Replay(new List<ScanPoint> { rp }, true);
          if (msg != null || rp.FailMhz == 27 || Dump(rp) != want) Fail("trunc2: cut TEST counted: " + msg + " " + Dump(rp)); }
        // 3: a whole line with an impossible live voltage keeps the proof at the step's own voltage
        { Journal j = fresh();
          j.Write("CONFIRM", mv, stock, ""); j.Write("PASS", mv, stock, "live 8");
          ScanPoint r = replay(j, false);
          if (r.Proofs.Count != 1 || r.Proofs[0].Mv != mv) Fail("trunc3: live 8 used " + Dump(r)); }
        // 4: the memory journal ignores a cut last line too
        { string mp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(mp)) File.Delete(mp);
          var mj = new MemJournal(dir, false);
          mj.Write("BASE", 0, 500.0, ""); mj.Write("TEST", 200, 0, ""); mj.Write("PASS", 200, 505.0, "");
          File.AppendAllText(mp, "2026-12-18 01:14:55 TEST 4");
          var ms = new MemState(); string msg = mj.Replay(ms, true);
          if (msg != null || ms.FailMhz != 0 || ms.PassMhz != 200) Fail("trunc4: cut memory line counted: " + msg + " " + MemDump(ms)); }
        // 5: a driver maximum off the 50 MHz grid ends the climb (it used to test +1000 again and again) (audit F-09)
        { var st = new MemState(); st.BaseGbps = 500; int steps = 0;
          while (true) {
              var n = MemScan.Next(st, 1025);
              if (n.Key == "DONE") break;
              if (++steps > 40) { Fail("trunc5: memory scan with max +1025 does not end"); break; }
              if (n.Value > 1025) Fail("trunc5: tested " + n.Value);
              MemJournal.Apply(st, n.Key == "CONFIRM" ? "CONFIRMED" : "PASS", n.Value, 500 + n.Value / 100.0);
          }
          if (st.PassMhz != 1000 || st.ConfirmedMhz <= 0) Fail("trunc5: climb " + MemDump(st)); }
        Console.WriteLine("truncated-line failures " + (bad - bad0));
    }

    // A GPU whose readings at one clock differ (RTX 5090 laptop, up to ~1.5 %): one slower reading is measured again.
    static void MemNoise(string dir) {
        string jp = Path.Combine(dir, "mem-journal.txt"); double ag;
        // 1: Sirasuy's second scan, the last climb step as it was read: 607 at +1200 under 610.1 at +1000
        { if (File.Exists(jp)) File.Delete(jp); var j = new MemJournal(dir, false); var st = new MemState();
          Action<string, int, double> rec = (k, f, g) => { j.Write(k, f, g, ""); MemJournal.Apply(st, k, f, g); };
          Action<string, string, int> next = (what, key, mhz) => { var n = MemScan.Next(st, 3000); if (n.Key != key || n.Value != mhz) Fail("mem noise: " + what + ": " + n.Key + " " + n.Value); };
          rec("BASE", 0, 599); double[] g0 = { 603, 602, 608, 609, 610.1 };
          for (int i = 0; i < 5; i++) { if (MemScan.SpeedVerdict(st, 200 * (i + 1), g0[i], out ag) != "PASS") Fail("mem noise: step " + i); rec("TEST", 200 * (i + 1), 0); rec("PASS", 200 * (i + 1), g0[i]); }
          string path = Path.Combine(dir, "mem-journal.txt"); string start = File.ReadAllText(path);
          rec("TEST", 1200, 0);
          if (MemScan.SpeedVerdict(st, 1200, 607, out ag) != "MAYBE" || ag != 610.1) Fail("mem noise: first slower reading " + ag);
          rec("MAYBE", 1200, 607); next("after MAYBE", "REF", 1000);
          rec("REF", 1000, 0); if (j.OpenStep() == null) Fail("mem noise: REF not open");
          rec("REFOK", 1000, 611); if (j.OpenStep() != null) Fail("mem noise: REFOK left open"); next("after REFOK", "TEST", 1200);
          rec("TEST", 1200, 0); if (MemScan.SpeedVerdict(st, 1200, 614, out ag) != "PASS") Fail("mem noise: 614 not a pass");
          rec("PASS", 1200, 614); if (st.SuspectMhz != 0 || st.SlowMhz != 0) Fail("mem noise: suspicion left"); next("cleared", "TEST", 1400);
          var rp = new MemState(); j.Replay(rp, false); if (MemDump(rp) != MemDump(st)) Fail("mem noise: replay " + MemDump(rp) + " vs " + MemDump(st));
          // really slower: three readings in a row, then SLOW
          File.WriteAllText(path, start); j.Replay(st, false); int slower = 0;
          for (int i = 0; i < 12 && st.SlowMhz == 0; i++) { var n = MemScan.Next(st, 3000); rec(n.Key, n.Value, 0);
              if (n.Key == "REF") { rec("REFOK", n.Value, 610); continue; }
              if (n.Value != 1200) { Fail("mem noise: slower run tests " + n.Value); break; }
              string v = MemScan.SpeedVerdict(st, 1200, 600, out ag); slower++; rec(v, 1200, 600); }
          if (st.SlowMhz != 1200 || slower != 3 || st.PassMhz != 1000) Fail("mem noise: slower " + slower + " " + MemDump(st));
          // a crash while measuring the lower clock again is that clock's FAIL; at stock it is no result
          File.WriteAllText(path, start); j.Write("TEST", 1200, 0, ""); j.Write("MAYBE", 1200, 607, ""); j.Write("REF", 1000, 0, "");
          if (j.Replay(st, true) == null || st.FailMhz != 1000 || st.SuspectMhz != 0) Fail("mem noise: crash in REF " + MemDump(st));
          File.WriteAllText(path, start); j.Write("REF", 0, 0, ""); if (j.Replay(st, true) == null || st.FailMhz != 0) Fail("mem noise: crash in REF at stock " + MemDump(st));
          // Continue measures stock again: the suspicion is forgotten, the clock simply tested again
          File.WriteAllText(path, start); j.Write("TEST", 1200, 0, ""); j.Write("MAYBE", 1200, 607, ""); j.Write("STOP", 0, 0, ""); j.Write("BASE", 0, 600, "");
          j.Replay(st, false); next("after Continue", "TEST", 1200);
          // a confirm run that read slower and is cleared stands as confirmed
          st.Clear(); foreach (var x in new[] { new[] { 0, 600 }, new[] { 200, 606 }, new[] { 400, 612 } }) MemJournal.Apply(st, x[0] == 0 ? "BASE" : "PASS", x[0], x[1]);
          MemJournal.Apply(st, "CONFIRM", 400, 0); MemJournal.Apply(st, "MAYBE", 400, 600); if (!st.SuspectConfirm || st.SuspectRef != 200) Fail("mem noise: confirm");
          MemJournal.Apply(st, "REF", 200, 0); MemJournal.Apply(st, "REFOK", 200, 606); MemJournal.Apply(st, "TEST", 400, 0); MemJournal.Apply(st, "CONFIRMED", 400, 612);
          if (st.ConfirmedMhz != 400 || st.SuspectMhz != 0) Fail("mem noise: confirm not kept " + MemDump(st)); File.Delete(jp); }
        // 2: whole climbs, +1 % speed per 600 MHz with random readings around it (0.4 % standard deviation): how often each rule ends one under +2000
        { var rnd = new Random(7); int oldEnds = 0, newEnds = 0, slowMissed = 0; const int N = 2000;
          Func<double> noise = () => { double s = 0; for (int i = 0; i < 12; i++) s += rnd.NextDouble(); return 1 + (s - 6) * 0.004; };
          Func<int, int, double> bw = (f, peak) => 600 * (1 + Math.Min(f, peak) / 60000.0 - Math.Max(0, f - peak) / 100.0 * 0.01);
          foreach (int mode in new[] { 0, 1, 2 }) for (int t = 0; t < N; t++) {
              int peak = mode == 2 ? 1000 : 9999; var st = new MemState(); int slow = 0;
              for (int i = 0; i < 200; i++) { var n = MemScan.Next(st, 2000); int f = n.Value; if (n.Key == "CONFIRM" || n.Key == "DONE" || st.PassMhz >= 2000) break;
                  double g = bw(f, peak) * noise(); MemJournal.Apply(st, n.Key, f, 0);
                  if (n.Key == "BASE") { MemJournal.Apply(st, "BASE", 0, g); continue; }
                  if (n.Key == "REF") { MemJournal.Apply(st, "REFOK", f, g); continue; }
                  string v = mode == 0 ? (MemScan.SlowAgainst(st, f, g) > 0 ? "SLOW" : "PASS") : MemScan.SpeedVerdict(st, f, g, out ag);
                  MemJournal.Apply(st, v, f, g); if (v == "SLOW") { slow = f; break; } }
              if (mode == 0 && slow > 0) oldEnds++; if (mode == 1 && slow > 0) newEnds++; if (mode == 2 && (slow == 0 || slow > 1600)) slowMissed++; }
          Console.WriteLine("noisy climbs called slower: one reading " + oldEnds + ", now " + newEnds + " of " + N + "; real slowdown from +1000 not found by +1600: " + slowMissed);
          if (newEnds > N / 50 || newEnds * 10 > oldEnds || slowMissed > N / 50) Fail("mem noise: rates"); }
    }

    static void MemSim(string dir, int only) {
        int bad0 = bad, runs = 0; memCoarse = memFine = 0;
        var tunes = new[] { new MemTuning(), new MemTuning { CoarseMhz = 100, FineMhz = 25 }, new MemTuning { StartMhz = 625, CoarseMhz = 75 }, new MemTuning { FineMhz = 25, MaxMhz = 1025 } };
        foreach (MemTuning tune in only < 0 ? tunes : new[] { tunes[only] })
        foreach (int edge in new[] { 30, 120, 450, 990, 1370, 2210, 2980, 3500 })
            foreach (int peak in new[] { 0, 300, 800, 1500, 2600, 9999 })
                foreach (int confDrop in new[] { 0, 60, 260 })
                    foreach (int reach in new[] { 9999, 700 }) {
                        runs++;
                        int driverMax = tune.MaxMhz > 0 ? tune.MaxMhz : 3000, fineMhz = tune.FineMhz;
                        string tag = "[" + tune.StartMhz + "/" + tune.CoarseMhz + "/" + fineMhz + "/" + driverMax + "] " + string.Format("mem edge {0} peak {1} conf-{2} reach {3}", edge, peak, confDrop, reach);
                        Func<int, double> bw = f => 500 * (1 + Math.Min(f, peak) / 14001.0) * (f > peak ? 1 - (f - peak) / 100.0 * 0.03 : 1);
                        string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
                        var j = new MemJournal(dir, false); var st = new MemState(); int steps = 0;
                        Action<string, int, double> rec = (k, f, g) => { j.Write(k, f, g, ""); MemJournal.Apply(st, k, f, g); };
                        while (true) {
                            var n = MemScan.Next(st, driverMax, tune);
                            if (n.Key == "DONE") { rec("DONE", n.Value, 0); break; }
                            if (++steps > 110) { Fail(tag + " no end"); break; }
                            int f = n.Value;
                            if (f > driverMax || f < 0) Fail(tag + " tested " + f);
                            // step length: short (2) only while nothing above has failed / slowed / been out of reach
                            int secs = MemScan.SecondsFor(n.Key, st, driverMax, 1, 2, 3, 4);
                            bool bounded = st.FailMhz > 0 || st.SlowMhz > 0 || st.LimitMhz > 0;
                            int wantS = n.Key == "BASE" ? 1 : n.Key == "CONFIRM" ? 4 : bounded || st.SuspectMhz > 0 ? 3 : 2;
                            if (secs != wantS) Fail(tag + " " + n.Key + " " + f + " runs " + secs + " not " + wantS + " (" + MemDump(st) + ")");
                            if (n.Key == "TEST") { if (secs == 2) memCoarse++; else memFine++; }
                            rec(n.Key, f, 0);
                            if (n.Key == "BASE") { rec("BASE", 0, bw(0)); continue; }
                            if (n.Key == "REF") { rec("REFOK", f, bw(f)); continue; }
                            if (f >= edge || (n.Key == "CONFIRM" && f >= edge - confDrop)) { rec("FAIL", f, 0); continue; }
                            if (f > reach) { rec("LIMIT", f, bw(f)); continue; }
                            double ag; string verdict = MemScan.SpeedVerdict(st, f, bw(f), out ag);   // the scan's own rule
                            if (verdict != "PASS") { rec(verdict, f, bw(f)); continue; }
                            rec(n.Key == "CONFIRM" ? "CONFIRMED" : "PASS", f, bw(f));
                        }
                        int best = st.Best();
                        // never recommend a clock with errors, nor one not confirmed
                        if (best >= edge - confDrop && best > 0) Fail(tag + " best " + best + " at/over the edge");
                        if (best > 0 && st.ConfirmedMhz != best) Fail(tag + " best " + best + " not confirmed (" + st.ConfirmedMhz + ")");
                        if (best > reach) Fail(tag + " best " + best + " not reachable");
                        // near the true sweet spot: the lowest clock within 0.5 % of the best bandwidth below every limit
                        int top = Math.Min(Math.Min(edge - confDrop - 1, reach), driverMax);
                        if (top >= 50) {
                            double peakBw = Enumerable.Range(0, top / fineMhz + 1).Select(i => bw(i * fineMhz)).Max();
                            int ideal = Enumerable.Range(0, top / fineMhz + 1).Select(i => i * fineMhz).First(x => bw(x) >= peakBw * 0.995);
                            if (ideal >= 100 && Math.Abs(best - ideal) > 100) Fail(tag + " best " + best + " far from " + ideal);
                        }
                        var rp = new MemState(); j.Replay(rp, false);
                        if (MemDump(rp) != MemDump(st)) Fail(tag + " replay differs: " + MemDump(rp) + " vs " + MemDump(st));
                        if ((j.OpenStep() != null) != (rp.Pending != null)) Fail(tag + " OpenStep disagrees with the replay");
                    }
        if (only <= 0) MemNoise(dir);
        // a crash mid-step = FAIL at that offset, and the scan continues below it
        {
            string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            var j = new MemJournal(dir, false);
            j.Write("BASE", 0, 0, ""); j.Write("BASE", 0, 500, ""); j.Write("TEST", 200, 0, ""); j.Write("PASS", 200, 507, ""); j.Write("TEST", 400, 0, "");
            var st = new MemState(); string msg = j.Replay(st, true);
            if (msg == null || st.FailMhz != 400 || st.PassMhz != 200) Fail("mem crash replay: " + MemDump(st));
            var n = MemScan.Next(st, 3000); if (n.Key != "TEST" || n.Value != 300) Fail("mem after crash: " + n.Key + " " + n.Value);
            if (j.Replay(new MemState(), true) != null) Fail("mem crash counted twice");
            File.Delete(jp);
        }
        {
            // audit F-13: an offset that passed its test but is LIMIT in the confirm is no longer the highest pass
            var st = new MemState();
            MemJournal.Apply(st, "BASE", 0, 500); MemJournal.Apply(st, "PASS", 1000, 520); MemJournal.Apply(st, "PASS", 1200, 525);
            MemJournal.Apply(st, "CONFIRM", 1200, 0); MemJournal.Apply(st, "LIMIT", 1200, 515);
            if (st.PassMhz != 1000 || st.ConfirmedMhz != 0 || st.Gbps.ContainsKey(1200) || st.Best() > 1000) Fail("mem LIMIT after pass: " + MemDump(st));
            var n = MemScan.Next(st, 3000); if (n.Key == "DONE" || n.Value >= 1200) Fail("mem after LIMIT: " + n.Key + " " + n.Value);
            // a confirmed offset that turns SLOW later stops being the confirmed one
            var s2 = new MemState();
            MemJournal.Apply(s2, "BASE", 0, 500); MemJournal.Apply(s2, "CONFIRMED", 800, 520); MemJournal.Apply(s2, "SLOW", 800, 505);
            if (s2.ConfirmedMhz != 0 || s2.PassMhz != 0) Fail("mem SLOW after confirm: " + MemDump(s2));
        }
        {
            // a confirm whose speed sags (issue 3): stock measured warm, one more confirm, then SLOW; never confirmed, always ends
            if (!MemScan.Sagged(195.1, 170.5) || MemScan.Sagged(965.6, 965.4) || MemScan.Sagged(195, 188) || MemScan.Sagged(0, 100)) Fail("mem Sagged");
            foreach (int sagFrom in new[] { 500, 300, 150, 9999 })   // offsets from here up sag every time; 9999: one sag only, by chance
            {
                string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
                var j = new MemJournal(dir, false); var st = new MemState(); int steps = 0, confirms = 0; bool chance = sagFrom == 9999; var order = new List<string>();
                Action<string, int, double> rec = (k, f, g) => { j.Write(k, f, g, ""); MemJournal.Apply(st, k, f, g); };
                while (true)
                {
                    var n = MemScan.Next(st, 500); int f = n.Value; double g = 180 + f * 0.03;
                    if (n.Key == "DONE") { rec("DONE", f, 0); break; }
                    if (++steps > 60) { Fail("mem sag " + sagFrom + ": no end"); break; }
                    order.Add(n.Key + f); rec(n.Key, f, 0);
                    if (n.Key == "CONFIRM")
                    {
                        confirms++;
                        if (chance || f >= sagFrom) { bool twice = st.SagMhz == f && st.SagTries > 0; chance = false; rec(twice ? "SLOW" : "SAG", f, g); if (!twice && (MemScan.Next(st, 500).Key != "REF" || MemScan.Next(st, 500).Value != 0)) Fail("mem sag: stock not measured next"); }
                        else rec("CONFIRMED", f, g);
                    }
                    else rec(n.Key == "BASE" ? "BASE" : n.Key == "REF" ? "REFOK" : "PASS", f, n.Key == "REF" ? g * 0.97 : g);
                    var rp = new MemState(); j.Replay(rp, false);
                    if (MemDump(rp) != MemDump(st) || rp.SagMhz != st.SagMhz || rp.SagTries != st.SagTries || rp.SagRef != st.SagRef) Fail("mem sag replay differs");
                    if (j.OpenStep() != null) Fail("mem sag: a step left open");
                }
                if (st.BaseGbps != 180) Fail("mem sag: the warm stock check replaced the reference");
                if (st.ConfirmedMhz >= sagFrom || st.Best() >= sagFrom) Fail("mem sag " + sagFrom + " confirmed " + st.ConfirmedMhz);
                if (sagFrom == 9999 && (st.ConfirmedMhz == 0 || confirms != 2)) Fail("mem sag by chance: " + st.ConfirmedMhz + " after " + confirms);
                if (sagFrom == 500 && st.ConfirmedMhz < 400) Fail("mem sag 500: nothing confirmed under it, " + string.Join(" ", order.ToArray()));
                File.Delete(jp);
            }
            // heat or another program: the scan stopped at the stock check; Continue measures stock anew and starts the count again
            var s3 = new MemState();
            foreach (var e in new[] { "BASE 0 180", "PASS 200 186", "CONFIRM 200 0", "SAG 200 186", "REF 0 0", "STOP 0 0" }) { string[] p = e.Split(' '); MemJournal.Apply(s3, p[0], int.Parse(p[1]), double.Parse(p[2])); }
            if (s3.ConfirmedMhz != 0 || s3.Done) Fail("mem sag stop");
            MemJournal.Apply(s3, "BASE", 0, 180); if (s3.SagMhz != 0 || s3.SagRef) Fail("mem sag kept over a new BASE");
        }
        {
            // audit F-15: invariant whole numbers
            int v;
            if (!Inv.TryInt("-1", out v) || v != -1 || Inv.TryInt("\u22121", out v)) Fail("Inv.TryInt");
        }
        if (memCoarse == 0 || memFine == 0) Fail("mem step lengths: coarse " + memCoarse + " fine " + memFine);
        {
            // SLOW compares within one session only (a BASE starts one): another day ran 2.4 % faster at every clock
            string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            var j = new MemJournal(dir, false);
            j.Write("BASE", 0, 0, ""); j.Write("BASE", 0, 579.3, ""); j.Write("TEST", 200, 0, ""); j.Write("PASS", 200, 586.5, "");
            j.Write("TEST", 400, 0, ""); j.Write("PASS", 400, 593.4, ""); j.Write("STOP", 0, 0, "");
            j.Write("BASE", 0, 0, ""); j.Write("BASE", 0, 565.6, "");          // Continue on a cooler / slower day
            var st = new MemState(); j.Replay(st, false);
            if (st.SessionGbps.Count != 0 || st.Gbps.Count != 2) Fail("mem session not started by BASE: " + MemDump(st));
            if (MemScan.SlowAgainst(st, 600, 572.4) > 0) Fail("mem SLOW against another session's speed");
            MemJournal.Apply(st, "PASS", 600, 572.4);
            if (MemScan.SlowAgainst(st, 800, 572.0) > 0) Fail("mem SLOW inside the noise (0.07 %)");
            if (MemScan.SlowAgainst(st, 800, 569.0) != 572.4) Fail("mem 0.6 % drop in one session not SLOW");
            if (MemScan.SlowAgainst(st, 800, 562.0) != 572.4) Fail("mem drop under stock not SLOW");
            if (MemScan.SlowAgainst(st, 600, 572.4) > 0) Fail("mem SLOW against itself");
            var rp = new MemState(); j.Write("PASS", 600, 572.4, ""); j.Replay(rp, false);
            if (MemDump(rp) != MemDump(st)) Fail("mem session replay differs: " + MemDump(rp) + " vs " + MemDump(st));
            File.Delete(jp);
        }
        Console.WriteLine("memory scenarios " + runs + ", failures " + (bad - bad0) + " (test steps: " + memCoarse + " short, " + memFine + " long)");
    }

    /// <summary>RTX 5090 laptop report (0.3.8): rows above a proven clock searched down from it, at the lower row's voltage.</summary>
    static void AboveProof(string dir) {
        int bad0 = bad;
        Func<List<ScanPoint>> fresh = () => new[] { new[] { 815, 2115 }, new[] { 840, 2220 }, new[] { 865, 2317 }, new[] { 890, 2407 }, new[] { 940, 2572 } }
            .Select((v, i) => new ScanPoint { Slot = i, VoltageMv = v[0], StockMhz = v[1] }).ToList();
        // limit / edge: 0 = none. Returns the tested clocks.
        Func<List<ScanPoint>, ScanPoint, int, int, int, Journal, List<int>> search = (pl, sp, hint, limit, edge, j) => {
            var tested = new List<int>(); sp.State = "testing";
            for (int i = 0; i < 100; i++) {
                int proven = Smart.ProvenBelow(pl, sp);
                NextStep n = Search.Next(sp, hint, 300, 0, 60, 300, proven);
                if (j != null) j.Write(n.Kind, sp.VoltageMv, n.Mhz, n.Note);
                Search.Apply(sp, n.Kind, n.Mhz, 0);
                if (n.Kind == "DONE" || n.Kind == "SKIP") return tested;
                tested.Add(n.Mhz);
                if (n.Mhz <= proven) Fail("proof: " + sp.VoltageMv + " mV tested " + n.Mhz + ", " + proven + " is proven lower");
                if (n.Mhz > sp.StockMhz + 300) Fail("proof: above the ceiling");
                string r = limit > 0 && n.Mhz >= limit ? "LIMIT" : edge > 0 && n.Mhz > edge ? "FAIL" : "PASS";
                if (j != null) j.Write(r, sp.VoltageMv, n.Mhz, r == "PASS" ? "live " + sp.VoltageMv + " mV" : "");
                Search.Apply(sp, r, n.Mhz, r == "PASS" ? sp.VoltageMv : 0);
            }
            Fail("proof: no convergence at " + sp.VoltageMv); return tested;
        };
        Action<ScanPoint, int, int> confirm = (sp, mhz, live) => { Search.Apply(sp, "CONFIRM", mhz, 0); Search.Apply(sp, "PASS", mhz, live); Search.Apply(sp, "DONE", mhz, 0); };
        // nothing above the proof can be reached: a few steps, then "same as lower", and it survives a replay
        {
            string jp = Path.Combine(dir, "scan-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            var j = new Journal(dir, false); var pl = fresh(); confirm(pl[1], 2520, 850);
            var t = search(pl, pl[2], 2520, 2530, 0, j);
            if (t.Count == 0 || t.Count > 3 || pl[2].State != "limited" || pl[2].AsLowerMhz != 2520 || pl[2].ColdDue) Fail("proof: limit case " + string.Join(" ", t) + " " + Dump(pl[2]));
            if (Smart.ProvenAt(pl, 865) != 2520 || Smart.ProofGone(pl, pl[2])) Fail("proof: limit case lost the proof");
            var rp = fresh(); j.Replay(rp, false);
            if (rp[2].State != "limited" || rp[2].AsLowerMhz != 2520) Fail("proof: replay " + Dump(rp[2]));
            // the lower clock fails its cold check: this row is searched after all
            Search.Apply(pl[1], "COLD", 2520, 0); Search.Apply(pl[1], "FAIL", 2520, 0);
            if (!Smart.ProofGone(pl, pl[2])) Fail("proof: gone proof not noticed");
            search(pl, pl[2], 0, 2530, 2475, null);
            if (pl[2].State != "done" || pl[2].StableMhz != 2475) Fail("proof: search after a gone proof " + Dump(pl[2]));
            if (Smart.ProofGone(pl, pl[2])) Fail("proof: still gone");
        }
        // every edge and limit: the best reachable clock is still found
        foreach (int proven in new[] { 2160, 2325, 2520, 2610 }) foreach (int hint in new[] { proven, proven + 75 })
            for (int edge = proven; edge <= proven + 300; edge += 15) foreach (bool lim in new[] { false, true }) {
                var pl = fresh(); confirm(pl[0], proven, 815);
                search(pl, pl[2], hint, lim ? edge + 15 : 0, lim ? 0 : edge, null);
                int cap = (2317 + 300) / 15 * 15, want = Math.Max(proven, Math.Min(edge, cap));
                int got = Smart.ProvenAt(pl, 865);
                if (got != want) Fail("proof: " + proven + " hint " + hint + " edge " + edge + (lim ? " limit" : " fail") + " found " + got + ", want " + want);
                if (want > proven && pl[2].State != "done" || want == proven && pl[2].State != "limited") Fail("proof: state " + Dump(pl[2]));
            }
        // below stock: a number only when stock really failed
        {
            var pl = fresh(); confirm(pl[1], 2520, 850); Search.Apply(pl[4], "LIMIT", 2565, 0);
            if (Smart.StockFailed(pl, pl[4])) Fail("proof: a limit read as a failed stock clock");
            Search.Apply(pl[4], "FAIL", 2565, 0);
            if (!Smart.StockFailed(pl, pl[4])) Fail("proof: failed stock clock not seen");
        }
        // "passed +N, may go higher": only when the user's setting ended the search
        {
            var pl = fresh(); search(pl, pl[1], 0, 0, 0, null);
            if (!Smart.StoppedBySetting(pl[1], 300) || Smart.StoppedBySetting(pl[1], 450) || Smart.StoppedBySetting(pl[1], 150)) Fail("setting: free climb " + Dump(pl[1]));
            foreach (int edge in new[] { 2235, 2400, 2490, 2505 }) foreach (bool lim in new[] { false, true }) {
                pl = fresh(); search(pl, pl[1], 0, lim ? edge + 15 : 0, lim ? 0 : edge, null);
                if (Smart.StoppedBySetting(pl[1], 300)) Fail("setting: a real limit at " + edge + " reads as the setting " + Dump(pl[1]));
            }
        }
        Console.WriteLine("above-proof failures " + (bad - bad0));
    }

    static int Main(string[] a) {
        // a[1] = one part of the suite (run.ps1 runs all of them at the same time, each in its own folder); none = everything
        string dir = a[0], part = a.Length > 1 ? a[1] : ""; const int mv = 900;
        if (part != "" && Array.IndexOf(new[] { "core0", "core1", "mem0", "mem1", "mem2", "mem3", "rest" }, part) < 0) { Console.WriteLine("unknown part " + part); return 2; }
        foreach (int stock in new[] { 2010, 2467 })   // on a clock bin, and off one (real curves have both)
        {
        if (part != "" && part != (stock == 2010 ? "core0" : "core1")) { runs += 9288; continue; }   // same numbering, so the same scenarios get a journal
        int[] ceils = { 0, 150, 300, 450, 600, 1000 };
        foreach (int ceil in ceils)
            for (int edgeOff = -400; edgeOff <= 1100; edgeOff += 35)
                foreach (int limOff in new[] { 0, 90, 320, 700 })
                    foreach (int confDrop in new[] { 0, 15, 45 })
                        foreach (int hint in new[] { 0, stock + 120, stock + 400 }) {
                            runs++;
                            int edge = stock + edgeOff, limit = limOff == 0 ? 0 : stock + limOff, conf = edge - confDrop;
                            string tag = string.Format("ceil {0} edge {1:+0;-0} lim {2} conf-{3} hint {4}", ceil, edgeOff, limOff, confDrop, hint);
                            bool journal = runs % 37 == 0; Journal j = null;
                            if (journal) { string jp = Path.Combine(dir, "scan-journal.txt"); if (File.Exists(jp)) File.Delete(jp); j = new Journal(dir, false); }
                            var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
                            Run(sp, ceil, edge, limit, conf, hint, j, tag, true);
                            if (!sp.Finished) Fail(tag + " not finished");
                            int cap = stock + ceil; if (limit > 0) cap = Math.Min(cap, limit - 1);
                            if (sp.StableMhz > Math.Min(conf, cap) && sp.StableMhz > 0) Fail(tag + " stable " + sp.StableMhz + " above truth " + Math.Min(conf, cap));
                            // optimal: within one bin (plus confirm drop back-off) of the best reachable, when that is above the floor
                            int best = Math.Min(conf, cap) / 15 * 15;
                            if (best >= stock - 300 + 60 && hint == 0 && sp.StableMhz < best - 15) Fail(tag + " stable " + sp.StableMhz + " but " + best + " was reachable");
                            if (journal) {
                                var rp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
                                j.Replay(new List<ScanPoint> { rp }, false);
                                if (Dump(rp) != Dump(sp)) Fail(tag + " replay differs: " + Dump(rp) + " vs " + Dump(sp));
                                if (j.OpenStep() != null) Fail(tag + " finished scan reads as an open step");
                            }
                        }
        Console.WriteLine("scenarios " + runs + ", failures " + bad);
        // ceiling changed after results exist
        int bad0 = bad;
        foreach (int edgeOff in new[] { 100, 250, 310, 480, 590, 900 })
            foreach (int first in new[] { 150, 300, 600 })
                foreach (int second in new[] { 0, 150, 300, 600, 1000 }) {
                    if (first == second) continue;
                    var sp = new ScanPoint { Slot = 1, VoltageMv = mv, StockMhz = stock };
                    int edge = stock + edgeOff; string tag = "edge +" + edgeOff + " ceil " + first + "->" + second;
                    Run(sp, first, edge, 0, edge, 0, null, tag, true);
                    int before = sp.StableMhz;
                    var pts = new List<ScanPoint> { sp };
                    Smart.Reopen(pts, second);
                    if (second < first && sp.State != "done") Fail(tag + " reopened by a LOWER ceiling");
                    if (!sp.Finished) Run(sp, second, edge, 0, edge, 0, null, tag, true);
                    int want = Math.Min(edge, stock + Math.Max(first, second)) / 15 * 15;
                    if (sp.StableMhz != want) Fail(tag + " final " + sp.StableMhz + " want " + want + " (before " + before + ")");
                    if (sp.StableMhz > edge) Fail(tag + " above truth");
                }
        Console.WriteLine("ceiling-change failures " + (bad - bad0));
        }
        if (part == "" || part == "rest") { CurveShape(dir); NoReading(); LowReading(); Reopened(); Cold(dir); Truncated(dir); Refute(dir); AboveProof(dir); Issues(dir); }
        if (part == "" || part.StartsWith("mem")) MemSim(dir, part == "" ? -1 : part[3] - '0');
        Console.WriteLine(bad == 0 ? (part == "" ? "ALL OK" : part + " OK") : "FAILED " + bad);
        return bad == 0 ? 0 : 1;
    }
}}
