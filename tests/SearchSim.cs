using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace GpuLab {
static class Sim {
    static int bad = 0, runs = 0;
    static void Fail(string s) { bad++; if (bad < 30) Console.WriteLine("FAIL " + s); }
    // edge = highest truly stable clock; limit = lowest clock the GPU can't reach (0 = none); confirmEdge = highest clock surviving the long run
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
    static string Dump(ScanPoint p) { return p.PassMhz + "/" + p.FailMhz + "/" + p.LimitMhz + "/" + p.ConfirmedMhz + "/" + p.StableMhz + "/" + p.State + "/" + p.LiveMv + "/c" + p.ColdMhz + (p.ColdReached ? "r" : "") + (p.ColdWarm ? "w" : "") + "/" + string.Join(",", p.Proofs.Select(q => q.Mv + ":" + q.Mhz)); }
    // The applied curve (Smart.Flatten): the pick is the top; BELOW it every point gets the clock the scan proved at
    // that real voltage or lower (minus the margin), never a guess, so a GPU with a lower power limit lands on a tuned
    // point instead of the stock one.
    static void CurveShape(string a0) {
        int bad0 = bad;
        var stock = new List<CurvePoint>();
        for (int mv = 600, slot = 0; mv <= 1100; mv += 5, slot++) { int f = 800 + (mv - 600) * 5; stock.Add(new CurvePoint { Slot = slot, VoltageMv = mv, FreqMhz = f, OffsetMhz = 0 }); }
        Func<int, int> stockAt = mv => 800 + (mv - 600) * 5;
        var plan = Smart.PlanScan(stock, 1010, 150);
        if (plan.Count != 7 || plan[0].VoltageMv != 860 || plan[6].VoltageMv != 1010) Fail("shape: plan " + plan.Count);
        if (Smart.PlanScan(stock, 1010, 200).Count != 9) Fail("shape: wider plan " + Smart.PlanScan(stock, 1010, 200).Count);
        // finer voltage steps: every normal point kept (same voltages = same journal rows), one real point between each pair
        {
            var fine = Smart.PlanScan(stock, 1010, 150, true);
            if (fine.Count != 13) Fail("fine: plan " + fine.Count);
            if (plan.Any(c => !fine.Any(f => f.VoltageMv == c.VoltageMv && f.Slot == c.Slot))) Fail("fine: lost a normal point");
            for (int i = 1; i < fine.Count; i++) if (fine[i].VoltageMv <= fine[i - 1].VoltageMv) Fail("fine: not sorted at " + i);
            if (fine[1].VoltageMv != 870) Fail("fine: midpoint of 860/885 is " + fine[1].VoltageMv + ", want 870 (tie goes low)");
            if (Smart.PlanScan(stock, 1010, 150, false).Count != 7) Fail("fine off changed the plan");
            // the real RTX 5070 Ti laptop curve: points 5-10 mV apart, unevenly
            var real = new List<CurvePoint>(); int sl = 0;
            foreach (int v in new[] { 785,790,795,800,810,815,820,825,835,840,845,850,860,865,870,875,885,890,895,900,910,915,920,925,935,940,945,950,960,965,970,975,985,990,995,1000,1010,1015 })
                real.Add(new CurvePoint { Slot = sl++, VoltageMv = v, FreqMhz = 2000 + v, OffsetMhz = 0 });
            var rc = Smart.PlanScan(real, 1010, 200); var rf = Smart.PlanScan(real, 1010, 200, true);
            if (rf.Count != rc.Count * 2 - 1) Fail("fine real: " + rc.Count + " -> " + rf.Count);
            for (int i = 1; i < rf.Count; i++) { int d = rf[i].VoltageMv - rf[i - 1].VoltageMv; if (d < 5 || d > 20) Fail("fine real: gap " + d + " mV at " + rf[i].VoltageMv); }
            Console.WriteLine("fine plan (real curve): " + string.Join(" ", rf.Select(q => q.VoltageMv.ToString()).ToArray()));
            // journal: a result at an in-between voltage is ignored when fine is off and back when it's on
            string jp = Path.Combine(a0, "scan-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
            var jj = new Journal(a0, false); int midMv = rf[1].VoltageMv;
            jj.Write("TEST", midMv, 2800, ""); jj.Write("PASS", midMv, 2800, "live " + midMv + " mV 2800 MHz 97%");
            jj.Write("TEST", rc[0].VoltageMv, 2700, ""); jj.Write("PASS", rc[0].VoltageMv, 2700, "");
            var full = Smart.PlanScan(real, 1010, 200, true); jj.Replay(full, false);
            var off = Smart.Visible(full, false); var on = Smart.Visible(full, true);
            if (on.Count != rf.Count) Fail("fine journal: on shows " + on.Count);
            // off: the normal rows + only the in-between row that holds a result (its proof must stay usable)
            if (off.Count != rc.Count + 1 || off[1].VoltageMv != midMv || off[1].PassMhz != 2800 || off[0].PassMhz != 2700) Fail("fine journal: off shows " + off.Count + " rows");
            if (Smart.Visible(Smart.PlanScan(real, 1010, 200, true), false).Count != rc.Count) Fail("fine off, nothing scanned: extra rows");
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
        // SameSpeed: the default margin keeps the old pick, a bigger one asks the voltage for more
        {
            var sp = new List<ScanPoint> { new ScanPoint { VoltageMv = 885, Slot = 1 }, new ScanPoint { VoltageMv = 910, Slot = 2 } };
            sp[0].Proofs.Add(new Proof { Mv = 885, Mhz = 2730 }); sp[1].Proofs.Add(new Proof { Mv = 910, Mhz = 2760 });
            Smart.Pick s15 = Smart.SameSpeed(sp, 2722, 15), s30 = Smart.SameSpeed(sp, 2722, 30), s60 = Smart.SameSpeed(sp, 2722, 60);
            if (s15 == null || s15.Mv != 885) Fail("same speed m15: " + (s15 == null ? "none" : s15.Mv.ToString()));
            if (s30 == null || s30.Mv != 910 || s30.Mhz != 2722) Fail("same speed m30: " + (s30 == null ? "none" : s30.Mv.ToString()));
            if (s60 != null) Fail("same speed m60 should find nothing, got " + s60.Mv);
        }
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
          // not reached under the old warm goal (COLDNA, up to 0.3.3): due once more; not reached now (COLDNR): final
          if (!sp.NeedsCold || sp.ColdReached || sp.State != "done") Fail("cold5: COLDNA not due again " + Dump(sp));
          rec(j, sp, "COLD", sp.StableMhz); rec(j, sp, "COLDNR", sp.StableMhz);
          if (sp.NeedsCold || sp.ColdReached || sp.State != "done") Fail("cold5: COLDNR " + Dump(sp));
          if (Dump(replay(j)) != Dump(sp)) Fail("cold5: replay " + Dump(replay(j)) + " vs " + Dump(sp));
          // a later, higher result (raised ceiling) is due again
          rec(j, sp, "DONE", sp.StableMhz + 15);
          if (!sp.NeedsCold) Fail("cold5: higher result not due again"); }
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
        Func<List<ScanPoint>> fresh = () => Smart.PlanScan(curve, 1000, 200, false);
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

    static void MemSim(string dir) {
        int bad0 = bad, runs = 0; const int driverMax = 3000; memCoarse = memFine = 0;
        foreach (int edge in new[] { 30, 120, 450, 990, 1370, 2210, 2980, 3500 })
            foreach (int peak in new[] { 0, 300, 800, 1500, 2600, 9999 })
                foreach (int confDrop in new[] { 0, 60, 260 })
                    foreach (int reach in new[] { 9999, 700 }) {
                        runs++;
                        string tag = string.Format("mem edge {0} peak {1} conf-{2} reach {3}", edge, peak, confDrop, reach);
                        Func<int, double> bw = f => 500 * (1 + Math.Min(f, peak) / 14001.0) * (f > peak ? 1 - (f - peak) / 100.0 * 0.03 : 1);
                        string jp = Path.Combine(dir, "mem-journal.txt"); if (File.Exists(jp)) File.Delete(jp);
                        var j = new MemJournal(dir, false); var st = new MemState(); int steps = 0;
                        Action<string, int, double> rec = (k, f, g) => { j.Write(k, f, g, ""); MemJournal.Apply(st, k, f, g); };
                        while (true) {
                            var n = MemScan.Next(st, driverMax);
                            if (n.Key == "DONE") { rec("DONE", n.Value, 0); break; }
                            if (++steps > 60) { Fail(tag + " no end"); break; }
                            int f = n.Value;
                            if (f > driverMax || f < 0) Fail(tag + " tested " + f);
                            // step length: short (2) only while nothing above has failed / slowed / been out of reach
                            int secs = MemScan.SecondsFor(n.Key, st, driverMax, 1, 2, 3, 4);
                            bool bounded = st.FailMhz > 0 || st.SlowMhz > 0 || st.LimitMhz > 0;
                            int wantS = n.Key == "BASE" ? 1 : n.Key == "CONFIRM" ? 4 : bounded ? 3 : 2;
                            if (secs != wantS) Fail(tag + " " + n.Key + " " + f + " runs " + secs + " not " + wantS + " (" + MemDump(st) + ")");
                            if (n.Key == "TEST") { if (secs == 2) memCoarse++; else memFine++; }
                            rec(n.Key, f, 0);
                            if (n.Key == "BASE") { rec("BASE", 0, bw(0)); continue; }
                            if (f >= edge || (n.Key == "CONFIRM" && f >= edge - confDrop)) { rec("FAIL", f, 0); continue; }
                            if (f > reach) { rec("LIMIT", f, bw(f)); continue; }
                            if (MemScan.SlowAgainst(st, f, bw(f)) > 0) { rec("SLOW", f, bw(f)); continue; }   // the scan's own rule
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
                            double peakBw = Enumerable.Range(0, top / 50 + 1).Select(i => bw(i * 50)).Max();
                            int ideal = Enumerable.Range(0, top / 50 + 1).Select(i => i * 50).First(x => bw(x) >= peakBw * 0.995);
                            if (ideal >= 100 && Math.Abs(best - ideal) > 100) Fail(tag + " best " + best + " far from " + ideal);
                        }
                        var rp = new MemState(); j.Replay(rp, false);
                        if (MemDump(rp) != MemDump(st)) Fail(tag + " replay differs: " + MemDump(rp) + " vs " + MemDump(st));
                        if ((j.OpenStep() != null) != (rp.Pending != null)) Fail(tag + " OpenStep disagrees with the replay");
                    }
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

    static int Main(string[] a) {
        string dir = a[0]; const int mv = 900;
        foreach (int stock in new[] { 2010, 2467 })   // on a clock bin, and off one (real curves have both)
        {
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
        CurveShape(dir);
        Cold(dir);
        Truncated(dir);
        Refute(dir);
        MemSim(dir);
        Console.WriteLine(bad == 0 ? "ALL OK" : "FAILED " + bad);
        return bad == 0 ? 0 : 1;
    }
}}
