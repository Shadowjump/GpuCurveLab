#!/usr/bin/env python3
"""
GpuCurveLab MCP Server (stdio, JSON-RPC 2.0, zero external dependencies).

Full-parity MCP interface for GPU Curve Lab:
- Read & analyze all %ProgramData%\\GpuCurveLab state files on any OS.
- Manage settings.txt, overlay.txt, and journals directly with validation.
- Control live GPU hardware on Windows via `GpuCurveLab.exe --cli <cmd> --out <tmp>`.

Protocol: Model Context Protocol (MCP) 2024-11-05 over stdio.
"""

from __future__ import annotations

import argparse
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

SERVER_NAME = "gpucurvelab-mcp"
SERVER_VERSION = "0.2.0"
PROTOCOL_VERSION = "2024-11-05"

DEFAULT_MARGIN_MHZ = 15
MAX_MARGIN_MHZ = 105
FINE_MHZ = 15


def default_data_dir() -> Path:
    env_dir = os.environ.get("GPUCURVELAB_DATA_DIR")
    if env_dir:
        return Path(env_dir)
    if platform.system() == "Windows":
        prog = os.environ.get("PROGRAMDATA", r"C:\ProgramData")
        return Path(prog) / "GpuCurveLab"
    return Path.home() / ".local" / "share" / "GpuCurveLab"


def default_exe_path() -> Optional[Path]:
    env_exe = os.environ.get("GPUCURVELAB_EXE")
    if env_exe:
        return Path(env_exe)
    repo_exe = Path(__file__).resolve().parent.parent / "GpuCurveLab.exe"
    if repo_exe.exists():
        return repo_exe
    for candidate in (
        Path(r"C:\Program Files\GpuCurveLab\GpuCurveLab.exe"),
        Path(r"C:\Program Files\GpuCurveLab Reapply\GpuCurveLab.exe"),
    ):
        if candidate.exists():
            return candidate
    return None


def _read_text(path: Path) -> Optional[str]:
    if not path.is_file():
        return None
    return path.read_text(encoding="utf-8", errors="replace")


def _read_kv(path: Path) -> Dict[str, str]:
    text = _read_text(path)
    if text is None:
        return {}
    out: Dict[str, str] = {}
    for line in text.splitlines():
        if "=" in line:
            k, v = line.split("=", 1)
            out[k.strip()] = v.strip()
    return out


def _write_kv_updates(path: Path, updates: Dict[str, Any]) -> Dict[str, str]:
    path.parent.mkdir(parents=True, exist_ok=True)
    current: List[Tuple[str, str]] = []
    seen = set()
    existing_text = _read_text(path)
    if existing_text:
        for line in existing_text.splitlines():
            if "=" in line:
                k, v = line.split("=", 1)
                ks = k.strip()
                if ks in updates:
                    current.append((ks, str(updates[ks])))
                    seen.add(ks)
                else:
                    current.append((ks, v.strip()))
    for k, v in updates.items():
        if k not in seen:
            current.append((k, str(v)))
    text = "\r\n".join(f"{k}={v}" for k, v in current) + "\r\n"
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(text, encoding="utf-8")
    tmp.replace(path)
    return dict(current)


def _try_int(value: Any, default: int = 0) -> int:
    try:
        return int(str(value).strip())
    except (ValueError, TypeError):
        return default


def _try_float(value: Any, default: float = 0.0) -> float:
    try:
        return float(str(value).strip())
    except (ValueError, TypeError):
        return default


def _round_grid(value: int, lo: int, hi: int, grid: int) -> int:
    rounded = round(value / float(grid)) * grid
    return max(lo, min(hi, int(rounded)))


def clamp_margin(mhz: int) -> int:
    return _round_grid(mhz, DEFAULT_MARGIN_MHZ, MAX_MARGIN_MHZ, FINE_MHZ)


# ---------------------------------------------------------------------------
# File parsers (mirroring src/CurveStore.cs, src/Lab.cs, src/GameClocks.cs,
# src/MemScan.cs, src/LabPaths.cs, src/Overlay.cs)
# ---------------------------------------------------------------------------

def parse_curve_store(data_dir: Path) -> Dict[str, Any]:
    kv = _read_kv(data_dir / "gpu-curve.txt")
    if not kv:
        return {"exists": False, "applied": False}

    manual = kv.get("manual", "").lower() == "true"
    raw_mv = _try_int(kv.get("mv"))
    raw_mhz = _try_int(kv.get("mhz"))
    core_mhz = _try_int(kv.get("coremhz")) if manual else 0
    mem_mhz = _try_int(kv.get("memmhz"))
    lowered: Dict[int, int] = {}
    for entry in kv.get("lowered", "").split(","):
        if ":" in entry:
            k, v = entry.split(":", 1)
            pmv, pmhz = _try_int(k), _try_int(v)
            if pmv > 0 and pmhz > 0:
                lowered[pmv] = pmhz

    mv = 0 if manual else raw_mv
    mhz = 0 if manual else raw_mhz
    has_core = mv > 0 or core_mhz != 0
    return {
        "exists": True,
        "applied": has_core or mem_mhz != 0,
        "mode": "manual" if manual else ("curve" if mv > 0 else "stock"),
        "mv": mv,
        "mhz": mhz,
        "stand_mv": raw_mv if manual else 0,
        "stand_mhz": raw_mhz if manual else 0,
        "core_offset_mhz": core_mhz,
        "mem_offset_mhz": mem_mhz,
        "margin_mhz": clamp_margin(_try_int(kv.get("margin"), DEFAULT_MARGIN_MHZ)),
        "auto_reapply": kv.get("auto", "").lower() == "true",
        "pending_guard": kv.get("pending", "").lower() == "true",
        "pending_at": kv.get("pendingat", ""),
        "note": kv.get("note", ""),
        "lowered_points_mv_to_mhz": lowered,
    }


def parse_settings(data_dir: Path) -> Dict[str, Any]:
    kv = _read_kv(data_dir / "settings.txt")
    step_default = 12 if _try_int(kv.get("finevolts"), 0) == 1 else 25
    return {
        "exists": bool(kv),
        "raw": kv,
        "max_above_stock_mhz": _try_int(kv.get("maxabove"), 300),
        "below_usual_mv": _try_int(kv.get("belowusual"), 200),
        "scan_from_mv": _try_int(kv.get("scanfrom"), 0),
        "scan_to_mv": _try_int(kv.get("scanto"), 0),
        "step_mv": _try_int(kv.get("stepmv"), step_default),
        "margin_mhz": clamp_margin(_try_int(kv.get("margin"), DEFAULT_MARGIN_MHZ)),
        "point_editor_enabled": _try_int(kv.get("pointedit"), 0) == 1,
        "core_tuning": {
            "coarse_step_mhz": _try_int(kv.get("corestep"), 60),
            "max_below_stock_mhz": _try_int(kv.get("corebelow"), 300),
            "step_seconds": _try_int(kv.get("coretest"), 30),
            "confirm_seconds": _try_int(kv.get("coreconfirm"), 120),
        },
        "mem_tuning": {
            "start_mhz": _try_int(kv.get("memstart"), 200),
            "max_mhz": _try_int(kv.get("memmax"), 0),
            "coarse_mhz": _try_int(kv.get("memstep"), 200),
            "fine_mhz": _try_int(kv.get("memfine"), 50),
            "margin_mhz": _try_int(kv.get("memmargin"), 50),
            "coarse_seconds": _try_int(kv.get("memclimb"), 30),
            "step_seconds": _try_int(kv.get("memtest"), 60),
            "confirm_seconds": _try_int(kv.get("memconfirm"), 300),
        },
    }


def update_settings(data_dir: Path, args: Dict[str, Any]) -> Dict[str, Any]:
    updates: Dict[str, Any] = {}
    if args.get("margin_mhz") is not None:
        updates["margin"] = clamp_margin(_try_int(args["margin_mhz"], DEFAULT_MARGIN_MHZ))
    if args.get("max_above_stock_mhz") is not None:
        updates["maxabove"] = max(0, min(1000, _try_int(args["max_above_stock_mhz"], 300)))
    if args.get("below_usual_mv") is not None:
        updates["belowusual"] = max(25, min(200, _try_int(args["below_usual_mv"], 200)))
    if args.get("scan_from_mv") is not None:
        v = _try_int(args["scan_from_mv"], 0)
        updates["scanfrom"] = 0 if v <= 0 else max(400, min(1500, v))
    if args.get("scan_to_mv") is not None:
        v = _try_int(args["scan_to_mv"], 0)
        updates["scanto"] = 0 if v <= 0 else max(400, min(1500, v))
    if args.get("step_mv") is not None:
        updates["stepmv"] = max(5, min(50, _try_int(args["step_mv"], 25)))
    if args.get("point_editor_enabled") is not None:
        updates["pointedit"] = 1 if bool(args["point_editor_enabled"]) else 0

    if args.get("core_step_mhz") is not None:
        updates["corestep"] = _round_grid(_try_int(args["core_step_mhz"], 60), 15, 60, 15)
    if args.get("core_max_below_mhz") is not None:
        updates["corebelow"] = _round_grid(_try_int(args["core_max_below_mhz"], 300), 60, 900, 15)
    if args.get("core_step_seconds") is not None:
        updates["coretest"] = max(30, min(600, _try_int(args["core_step_seconds"], 30)))
    if args.get("core_confirm_seconds") is not None:
        updates["coreconfirm"] = max(120, min(3600, _try_int(args["core_confirm_seconds"], 120)))

    if args.get("mem_start_mhz") is not None:
        updates["memstart"] = _round_grid(_try_int(args["mem_start_mhz"], 200), 25, 1000, 25)
    if args.get("mem_max_mhz") is not None:
        v = _try_int(args["mem_max_mhz"], 0)
        updates["memmax"] = 0 if v <= 0 else _round_grid(v, 25, 6000, 25)
    if args.get("mem_coarse_mhz") is not None:
        updates["memstep"] = _round_grid(_try_int(args["mem_coarse_mhz"], 200), 50, 200, 25)
    if args.get("mem_fine_mhz") is not None:
        updates["memfine"] = _round_grid(_try_int(args["mem_fine_mhz"], 50), 25, 50, 25)
    if args.get("mem_margin_mhz") is not None:
        updates["memmargin"] = _round_grid(_try_int(args["mem_margin_mhz"], 50), 50, 300, 25)
    if args.get("mem_coarse_seconds") is not None:
        updates["memclimb"] = max(30, min(300, _try_int(args["mem_coarse_seconds"], 30)))
    if args.get("mem_step_seconds") is not None:
        updates["memtest"] = max(60, min(600, _try_int(args["mem_step_seconds"], 60)))
    if args.get("mem_confirm_seconds") is not None:
        updates["memconfirm"] = max(300, min(3600, _try_int(args["mem_confirm_seconds"], 300)))

    if not updates:
        return {"ok": False, "error": "No recognized setting keys provided."}

    _write_kv_updates(data_dir / "settings.txt", updates)
    return {"ok": True, "updated": updates, "settings": parse_settings(data_dir)}


def parse_overlay_settings(data_dir: Path) -> Dict[str, Any]:
    kv = _read_kv(data_dir / "overlay.txt")
    return {"exists": bool(kv), "settings": kv}


def update_overlay_settings(data_dir: Path, updates: Dict[str, Any]) -> Dict[str, Any]:
    if not updates:
        return {"ok": False, "error": "No overlay settings provided."}
    clean: Dict[str, Any] = {}
    for k, v in updates.items():
        if isinstance(v, bool):
            clean[str(k)] = "true" if v else "false"
        else:
            clean[str(k)] = str(v)
    _write_kv_updates(data_dir / "overlay.txt", clean)
    return {"ok": True, "updated": clean, "overlay": parse_overlay_settings(data_dir)}


def parse_load_test_results(data_dir: Path) -> Dict[str, Any]:
    text = _read_text(data_dir / "load-test.txt")
    if text is None:
        return {"exists": False, "lines": []}
    lines = [ln for ln in text.splitlines() if ln.strip()]
    return {"exists": True, "line_count": len(lines), "lines": lines[-100:]}


def reset_journal_file(data_dir: Path, filename: str, confirm: bool) -> Dict[str, Any]:
    if not confirm:
        return {"ok": False, "error": "Refusing to reset journal without confirm=true."}
    path = data_dir / filename
    if not path.exists():
        return {"ok": True, "file": filename, "message": "Journal did not exist; nothing to reset."}
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    backup = data_dir / f"{path.stem}.backup-{stamp}.txt"
    shutil.copy2(path, backup)
    path.unlink()
    return {"ok": True, "file": filename, "backup": str(backup)}


def parse_power_limit(data_dir: Path) -> Dict[str, Any]:
    kv = _read_kv(data_dir / "power-limit.txt")
    mw = _try_int(kv.get("mw"), 0)
    return {"exists": mw > 0, "mw": mw, "watts": round(mw / 1000.0, 1) if mw > 0 else 0}


def parse_profile(data_dir: Path) -> Dict[str, Any]:
    text = _read_text(data_dir / "profile.txt")
    if text is None:
        return {"exists": False, "phases": []}
    typical_mv = 0
    typical_mhz = 0
    timestamp = ""
    phases: List[Dict[str, Any]] = []
    heavy_mv = 0
    heavy_mhz = 0
    idle_mv = 0
    idle_temp_c = 0

    for line in text.splitlines():
        parts = line.split()
        if not parts:
            continue
        if parts[0] == "typical" and len(parts) >= 3:
            typical_mv = _try_int(parts[1])
            typical_mhz = _try_int(parts[2])
            if len(parts) >= 4:
                timestamp = parts[3]
        elif parts[0] == "phase" and len(parts) >= 8:
            name = parts[1]
            med_mhz = _try_int(parts[2])
            med_mv = _try_int(parts[3])
            med_w = _try_float(parts[4])
            med_temp = _try_int(parts[5])
            max_temp = _try_int(parts[6])
            main_limit = parts[7].replace("_", " ")
            load_pct = _try_int(parts[8], -1) if len(parts) >= 9 else -1
            phases.append({
                "name": name,
                "med_mhz": med_mhz,
                "med_mv": med_mv,
                "med_w": med_w,
                "med_temp_c": med_temp,
                "max_temp_c": max_temp,
                "main_limit": main_limit,
                "med_load_pct": load_pct,
            })
            if name == "Heavy":
                heavy_mhz = med_mhz
                heavy_mv = med_mv
            elif name == "Idle":
                idle_mv = med_mv
                idle_temp_c = med_temp

    heavy_slower = (
        typical_mhz > 0
        and heavy_mv > 0
        and heavy_mhz > 0
        and heavy_mhz < typical_mhz - 30
    )
    return {
        "exists": True,
        "timestamp": timestamp,
        "typical_mv": typical_mv,
        "typical_mhz": typical_mhz,
        "heavy_mv": heavy_mv,
        "heavy_mhz": heavy_mhz,
        "heavy_slower": heavy_slower,
        "idle_mv": idle_mv,
        "idle_temp_c": idle_temp_c,
        "phases": phases,
    }


def parse_stock_curve(data_dir: Path) -> List[Dict[str, int]]:
    text = _read_text(data_dir / "stock-curve.txt")
    if not text:
        return []
    pts: List[Dict[str, int]] = []
    for line in text.splitlines():
        parts = line.split()
        if len(parts) == 3 and parts[0].isdigit():
            pts.append({
                "slot": _try_int(parts[0]),
                "mv": _try_int(parts[1]),
                "stock_mhz": _try_int(parts[2]),
            })
    return pts


def parse_gpu_info(data_dir: Path) -> Dict[str, Any]:
    text = _read_text(data_dir / "gpu-info.txt")
    if text is None:
        return {"exists": False}
    info: Dict[str, Any] = {"exists": True, "raw_length": len(text)}
    lines = text.splitlines()
    if lines:
        info["header"] = lines[0]
    patterns = {
        "gpu_name": r"^name:\s*(.+)$",
        "windows": r"^Windows:\s*(.+)$",
        "power_status": r"^Power:\s*(.+)$",
        "power_limit": r"^power limit:\s*(.+)$",
        "now": r"^now:\s*(.+)$",
        "curve_summary": r"^(\d+\s+points,\s+.+)$",
        "core_offset_range": r"^driver core offset range:\s*(.+)$",
        "memory_offset": r"^memory offset:\s*(.+)$",
        "other_tuners": r"^other tuning tools running:\s*(.+)$",
        "reapply_task": r"^reapply task:\s*(.+)$",
        "temp_thresholds": r"^temperature thresholds .*?:\s*(.+)$",
        "pause_at_c": r"^pause tests at:\s*(\d+)\s*C",
        "safety_margin": r"^safety margin:\s*(\d+)\s*MHz",
    }
    for key, pat in patterns.items():
        rx = re.compile(pat)
        for line in lines:
            m = rx.match(line.strip())
            if m:
                info[key] = m.group(1).strip()
                break
    return info


GAME_LINE_RE = re.compile(
    r"^\S+ \S+ GAME \d+ \d+ curve (\d+) MHz @ (\d+) mV margin (\d+) usual (\d+): "
    r"light (\d+) MHz (\d+) mV (\d+) W, heavy (\d+) MHz (\d+) mV (\d+) W$"
)


@dataclass
class ScanPointState:
    voltage_mv: int
    stock_mhz: int = 0
    pass_mhz: int = 0
    fail_mhz: int = 0
    limit_mhz: int = 0
    confirmed_mhz: int = 0
    stable_mhz: int = 0
    live_mv: int = 0
    hot_mhz: int = 0
    cold_mhz: int = 0
    cold_reached: bool = False
    state: str = "planned"
    pending: Optional[str] = None
    started_kind: Optional[str] = None
    started_mhz: int = 0
    proofs: List[Tuple[int, int]] = field(default_factory=list)
    fail_notes: List[str] = field(default_factory=list)

    def clear(self) -> None:
        self.pass_mhz = self.fail_mhz = self.limit_mhz = 0
        self.confirmed_mhz = self.stable_mhz = self.live_mv = 0
        self.hot_mhz = self.cold_mhz = 0
        self.cold_reached = False
        self.state = "planned"
        self.pending = self.started_kind = None
        self.started_mhz = 0
        self.proofs.clear()
        self.fail_notes.clear()


def _min_nz(a: int, b: int) -> int:
    if a == 0:
        return b
    if b == 0:
        return a
    return min(a, b)


def _drop_above(sp: ScanPointState, mhz: int) -> None:
    if sp.confirmed_mhz >= mhz:
        sp.confirmed_mhz = 0
    if sp.pass_mhz >= mhz:
        sp.pass_mhz = sp.confirmed_mhz


def parse_scan_journal(data_dir: Path, dry_run: bool = False) -> Dict[str, Any]:
    fname = "scan-journal-dry.txt" if dry_run else "scan-journal.txt"
    path = data_dir / fname
    text = _read_text(path)
    if text is None:
        return {"exists": False, "file": fname, "points": [], "game_clocks": [], "crashes": []}

    last_nl = text.rfind("\n")
    complete = text[: last_nl + 1] if last_nl >= 0 else ""
    lines = [ln.strip() for ln in complete.splitlines() if ln.strip()]

    stock_by_mv = {p["mv"]: p["stock_mhz"] for p in parse_stock_curve(data_dir)}
    points_map: Dict[int, ScanPointState] = {}
    game_clocks: Dict[str, Dict[str, Any]] = {}
    done_seen: Dict[int, int] = {}
    options_lines: List[str] = []
    crashes: List[Dict[str, Any]] = []
    open_step: Optional[Dict[str, Any]] = None
    event_counts: Dict[str, int] = {}

    def get_pt(mv: int) -> ScanPointState:
        if mv not in points_map:
            points_map[mv] = ScanPointState(voltage_mv=mv, stock_mhz=stock_by_mv.get(mv, 0))
        return points_map[mv]

    for raw in lines:
        f = raw.split(" ")
        if len(f) < 5:
            continue
        ts = f"{f[0]} {f[1]}"
        kind = f[2]
        event_counts[kind] = event_counts.get(kind, 0) + 1
        if kind == "OPTIONS":
            options_lines.append(" ".join(f[5:]) if len(f) > 5 else "")
            continue
        if kind == "RESET":
            points_map.clear()
            game_clocks.clear()
            done_seen.clear()
            crashes.clear()
            options_lines.clear()
            open_step = None
            continue
        if kind == "WARMUP":
            continue

        try:
            mv = int(f[3])
            mhz = int(f[4])
        except ValueError:
            continue

        note = " ".join(f[5:]) if len(f) > 5 else ""

        if kind == "GAME":
            m = GAME_LINE_RE.match(raw)
            if m:
                v = [int(x) for x in m.groups()]
                key = f"{v[1]}/{v[0]}/{v[2]}/{v[3]}"
                game_clocks[key] = {
                    "curve_mhz": v[0],
                    "curve_mv": v[1],
                    "margin_mhz": v[2],
                    "usual_mhz": v[3],
                    "light_mhz": v[4],
                    "light_mv": v[5],
                    "light_w": v[6],
                    "heavy_mhz": v[7],
                    "heavy_mv": v[8],
                    "heavy_w": v[9],
                }
            continue

        if kind in ("TEST", "CONFIRM", "COLD", "RUN"):
            open_step = {"timestamp": ts, "kind": kind, "mv": mv, "mhz": mhz}
        else:
            open_step = None

        if kind == "DONE":
            if done_seen.get(mv) != mhz:
                done_seen[mv] = mhz
                game_clocks = {k: val for k, val in game_clocks.items() if k.startswith("0/")}
        elif kind == "FAIL":
            done_seen.pop(mv, None)
            game_clocks = {k: val for k, val in game_clocks.items() if k.startswith("0/")}

        if mv <= 0:
            continue

        sp = get_pt(mv)
        live_mv = 0
        ran_mhz = 0
        if len(f) >= 7 and f[5] == "live":
            cand = _try_int(f[6], 0)
            if 400 <= cand <= 1500:
                live_mv = cand
        if kind == "PASS" and len(f) >= 10 and f[5] == "live" and f[9] == "MHz":
            ran_mhz = _try_int(f[8], 0)

        if kind in ("TEST", "CONFIRM"):
            sp.pending = kind
            sp.started_kind = kind
            sp.started_mhz = mhz
            if sp.state not in ("done", "failed", "limited"):
                sp.state = "testing"
        elif kind in ("COLD", "RUN"):
            sp.pending = "COLD"
        elif kind in ("COLDOK", "COLDNA", "COLDNR", "COLDNH"):
            if sp.pending in ("COLD", None):
                sp.cold_mhz = mhz
                sp.cold_reached = kind == "COLDOK"
            sp.pending = None
        elif kind == "PASS":
            if mhz >= sp.pass_mhz:
                sp.pass_mhz = mhz
                if live_mv > 0:
                    sp.live_mv = live_mv
            if sp.pending == "CONFIRM" or (
                sp.pending is None and sp.started_kind == "CONFIRM" and sp.started_mhz == mhz
            ):
                sp.pass_mhz = mhz
                sp.confirmed_mhz = mhz
                sp.hot_mhz = ran_mhz
                if live_mv > 0:
                    sp.live_mv = live_mv
                sp.proofs.append((live_mv if live_mv > 0 else mv, mhz))
            sp.pending = None
            sp.started_kind = None
        elif kind == "FAIL":
            if sp.pending == "COLD":
                sp.state = "testing"
                sp.stable_mhz = 0
                sp.cold_mhz = 0
                sp.cold_reached = False
            sp.fail_mhz = _min_nz(sp.fail_mhz, mhz)
            _drop_above(sp, mhz)
            sp.proofs = [p for p in sp.proofs if p[1] < mhz]
            sp.fail_notes.append(f"{ts} {mhz} MHz: {note}" if note else f"{ts} {mhz} MHz")
            if any(w in note.lower() for w in ("crash", "freeze", "driver reset", "lost", "stopped responding")):
                crashes.append({"timestamp": ts, "mv": mv, "mhz": mhz, "note": note})
            sp.pending = None
            sp.started_kind = None
        elif kind == "LIMIT":
            sp.limit_mhz = _min_nz(sp.limit_mhz, mhz)
            _drop_above(sp, mhz)
            sp.pending = None
            sp.started_kind = None
        elif kind == "DONE":
            sp.stable_mhz = mhz
            sp.state = "done" if mhz > 0 else "failed"
            sp.pending = None
        elif kind == "SKIP":
            sp.stable_mhz = 0
            sp.state = "limited"
            sp.pending = None
        else:
            sp.pending = None
            if kind != "PAUSE":
                sp.started_kind = None

    points = sorted(points_map.values(), key=lambda p: p.voltage_mv)
    return {
        "exists": True,
        "file": fname,
        "line_count": len(lines),
        "event_counts": event_counts,
        "last_options": options_lines[-1] if options_lines else "",
        "open_step": open_step,
        "crashes": crashes,
        "game_clocks": list(game_clocks.values()),
        "points": points,
    }


def _refuted(points: List[ScanPointState], proof: Tuple[int, int]) -> bool:
    pmv, pmhz = proof
    return any(q.fail_mhz > 0 and q.fail_mhz <= pmhz and q.voltage_mv >= pmv for q in points)


def proven_at(points: List[ScanPointState], mv: int) -> int:
    best = 0
    for sp in points:
        for p in sp.proofs:
            if p[0] <= mv and p[1] > best and not _refuted(points, p):
                best = p[1]
    return best


def compute_picks(
    points: List[ScanPointState],
    profile: Dict[str, Any],
    margin_mhz: int,
) -> Dict[str, Any]:
    candidates: List[Dict[str, Any]] = []
    for sp in sorted(points, key=lambda p: p.voltage_mv):
        prov = proven_at(points, sp.voltage_mv)
        if prov > 0:
            mhz = prov - margin_mhz
            candidates.append({
                "mv": sp.voltage_mv,
                "mhz": mhz,
                "proven_mhz": prov,
                "mhz_per_mv": round(mhz / sp.voltage_mv, 4) if sp.voltage_mv > 0 else 0,
            })

    if not candidates:
        return {"same_speed": None, "best_efficiency": None, "max_oc": None, "ref_mv": 0, "ref_mhz": 0}

    typical_mhz = profile.get("typical_mhz", 0)
    typical_mv = profile.get("typical_mv", 0)
    heavy_mhz = profile.get("heavy_mhz", 0)
    heavy_mv = profile.get("heavy_mv", 0)

    def pick_same_speed(target_mhz: int) -> Optional[Dict[str, Any]]:
        if target_mhz <= 0:
            return None
        for c in candidates:
            if c["mhz"] >= target_mhz:
                return {"mv": c["mv"], "mhz": target_mhz, "proven_mhz": c["proven_mhz"]}
        return None

    full_same = pick_same_speed(typical_mhz)
    heavy_counts = bool(profile.get("heavy_slower") and full_same is None)
    ref_mv = heavy_mv if heavy_counts else typical_mv
    ref_mhz = heavy_mhz if heavy_counts else typical_mhz
    same_speed = full_same if not heavy_counts else pick_same_speed(heavy_mhz)

    best_eff = max(candidates, key=lambda c: (c["mhz_per_mv"], -c["mv"]))
    best_eff_pick = {
        "mv": best_eff["mv"],
        "mhz": best_eff["mhz"],
        "proven_mhz": best_eff["proven_mhz"],
        "mhz_per_mv": best_eff["mhz_per_mv"],
    }

    max_mhz = max(c["mhz"] for c in candidates)
    max_oc_cand = min((c for c in candidates if c["mhz"] >= max_mhz), key=lambda c: c["mv"])
    max_oc_pick = {
        "mv": max_oc_cand["mv"],
        "mhz": max_oc_cand["mhz"],
        "proven_mhz": max_oc_cand["proven_mhz"],
    }

    for pick in (same_speed, best_eff_pick, max_oc_pick):
        if pick and ref_mv > 0 and ref_mhz > 0:
            ratio = ((pick["mv"] / ref_mv) ** 2) * (pick["mhz"] / ref_mhz)
            pick["estimated_power_change_pct"] = round((ratio - 1.0) * 100.0, 1)
            pick["voltage_delta_mv"] = pick["mv"] - ref_mv
            pick["clock_delta_mhz"] = pick["mhz"] - ref_mhz

    return {
        "ref_mv": ref_mv,
        "ref_mhz": ref_mhz,
        "compared_against": "heavy" if heavy_counts else "full",
        "margin_mhz": margin_mhz,
        "same_speed": same_speed,
        "best_efficiency": best_eff_pick,
        "max_oc": max_oc_pick,
    }


def parse_mem_journal(data_dir: Path, dry_run: bool = False) -> Dict[str, Any]:
    """Parse mem-journal.txt matching src/MemScan.cs MemJournal.Write format:
    '{yyyy-MM-dd} {HH:mm:ss} {KIND} {mhz} {gbps:F1} {note}'
    """
    fname = "mem-journal-dry.txt" if dry_run else "mem-journal.txt"
    text = _read_text(data_dir / fname)
    if text is None:
        return {"exists": False, "file": fname}

    # Ignore incomplete trailing line like JournalFile.ReadCompleteLines
    last_nl = text.rfind("\n")
    complete = text[: last_nl + 1] if last_nl >= 0 else ""
    lines = [ln.strip() for ln in complete.splitlines() if ln.strip()]

    base_gbps = 0.0
    pass_mhz = 0
    fail_mhz = 0
    slow_mhz = 0
    limit_mhz = 0
    confirmed_mhz = 0
    results: Dict[int, Dict[str, Any]] = {}
    open_step: Optional[Dict[str, Any]] = None

    for raw in lines:
        f = raw.split()
        if len(f) < 4:
            continue
        ts = f"{f[0]} {f[1]}"
        kind = f[2]
        if kind == "RESET":
            base_gbps = 0.0
            pass_mhz = fail_mhz = slow_mhz = limit_mhz = confirmed_mhz = 0
            results.clear()
            open_step = None
            continue
        if kind in ("OPTIONS", "STOP", "PAUSE"):
            open_step = None
            continue

        offset = _try_int(f[3], 0)
        # Real MemJournal format stores gbps as bare float in field f[4]
        gbps = 0.0
        note_start = 4
        if len(f) >= 5:
            try:
                gbps = float(f[4])
                note_start = 5
            except ValueError:
                gbps = 0.0
                note_start = 4
        note = " ".join(f[note_start:])
        if gbps <= 0.0:
            gbps_m = re.search(r"(\d+(?:\.\d+)?)\s*GB/s", note)
            if gbps_m:
                gbps = float(gbps_m.group(1))

        if kind in ("TEST", "CONFIRM"):
            open_step = {"timestamp": ts, "kind": kind, "offset_mhz": offset}
            continue
        open_step = None

        w_match = re.search(r"\bW=(\d+(?:\.\d+)?)", note)
        watts = float(w_match.group(1)) if w_match else 0.0

        if kind == "BASE" and gbps > 0:
            base_gbps = gbps
        elif kind == "PASS":
            if offset > pass_mhz:
                pass_mhz = offset
            entry: Dict[str, Any] = {"status": "pass", "gbps": gbps, "note": note}
            if watts > 0:
                entry["watts"] = watts
            results[offset] = entry
        elif kind == "CONFIRMED":
            if offset > pass_mhz:
                pass_mhz = offset
            confirmed_mhz = offset
            entry = {"status": "confirmed", "gbps": gbps, "note": note}
            if watts > 0:
                entry["watts"] = watts
            results[offset] = entry
        elif kind == "FAIL":
            fail_mhz = _min_nz(fail_mhz, offset)
            results[offset] = {"status": "fail", "gbps": gbps, "note": note}
        elif kind == "SLOW":
            slow_mhz = _min_nz(slow_mhz, offset)
            results[offset] = {"status": "slow", "gbps": gbps, "note": note}
        elif kind == "LIMIT":
            limit_mhz = _min_nz(limit_mhz, offset)
            results[offset] = {"status": "limit", "gbps": gbps, "note": note}

    return {
        "exists": True,
        "file": fname,
        "line_count": len(lines),
        "base_gbps": base_gbps,
        "highest_pass_mhz": pass_mhz,
        "lowest_fail_mhz": fail_mhz,
        "lowest_slow_mhz": slow_mhz,
        "lowest_limit_mhz": limit_mhz,
        "confirmed_mhz": confirmed_mhz,
        "open_step": open_step,
        "results": [{"offset_mhz": k, **v} for k, v in sorted(results.items())],
    }


def parse_reapply_log(data_dir: Path, tail: int = 30) -> Dict[str, Any]:
    text = _read_text(data_dir / "gpu-reapply.log")
    if text is None:
        return {"exists": False, "lines": []}
    lines = [ln for ln in text.splitlines() if ln.strip()]
    return {"exists": True, "total_lines": len(lines), "lines": lines[-max(1, min(tail, 200)):]}


def serialize_point(sp: ScanPointState, margin_mhz: int, all_points: List[ScanPointState]) -> Dict[str, Any]:
    prov = proven_at(all_points, sp.voltage_mv)
    return {
        "voltage_mv": sp.voltage_mv,
        "stock_mhz": sp.stock_mhz,
        "state": sp.state,
        "pass_mhz": sp.pass_mhz,
        "confirmed_mhz": sp.confirmed_mhz,
        "stable_mhz": sp.stable_mhz,
        "fail_mhz": sp.fail_mhz,
        "limit_mhz": sp.limit_mhz,
        "live_mv": sp.live_mv,
        "hot_mhz": sp.hot_mhz,
        "cold_mhz": sp.cold_mhz,
        "cold_reached": sp.cold_reached,
        "proven_at_or_below_mhz": prov,
        "recommended_mhz_with_margin": max(0, prov - margin_mhz) if prov > 0 else 0,
        "proof_count": len(sp.proofs),
        "fail_notes": sp.fail_notes,
    }


# ---------------------------------------------------------------------------
# Advisor / Suggestions Engine
# ---------------------------------------------------------------------------

def generate_recommendations(data_dir: Path, margin_override: Optional[int] = None) -> Dict[str, Any]:
    profile = parse_profile(data_dir)
    settings = parse_settings(data_dir)
    curve = parse_curve_store(data_dir)
    scan = parse_scan_journal(data_dir)
    mem = parse_mem_journal(data_dir)
    info = parse_gpu_info(data_dir)
    power = parse_power_limit(data_dir)

    margin = clamp_margin(margin_override) if margin_override is not None else settings["margin_mhz"]
    points: List[ScanPointState] = scan.get("points", []) if scan.get("exists") else []
    picks = compute_picks(points, profile, margin) if points else {}

    suggestions: List[Dict[str, str]] = []
    warnings: List[str] = []

    if not profile.get("exists"):
        suggestions.append({
            "priority": "high",
            "topic": "profile",
            "message": "No GPU profile found yet. Run run_profile (~7 min) or Step 1 ('Profile my GPU') first so scans are planned around your real full-load voltage and clock.",
        })
    elif profile.get("heavy_slower"):
        suggestions.append({
            "priority": "info",
            "topic": "load_gap",
            "message": (
                f"Heavy load runs slower than light/full load ({profile['heavy_mhz']} MHz vs "
                f"{profile['typical_mhz']} MHz). This usually means your GPU hits a power or thermal limit under heavy games."
            ),
        })

    if not scan.get("exists") or not points:
        suggestions.append({
            "priority": "high",
            "topic": "scan",
            "message": "No core scan journal found yet. After profiling, run run_scan to find proven stable voltage/frequency points.",
        })
    else:
        open_step = scan.get("open_step")
        if open_step:
            warnings.append(
                f"The scan journal has an unfinished step ({open_step['kind']} {open_step['mhz']} MHz @ "
                f"{open_step['mv']} mV at {open_step['timestamp']}). Either a scan is running now, or the last run crashed/froze mid-step."
            )
        pending_cold = [p for p in points if p.state == "done" and p.stable_mhz > 0 and p.cold_mhz < p.stable_mhz]
        if pending_cold:
            suggestions.append({
                "priority": "medium",
                "topic": "cold_check",
                "message": (
                    f"{len(pending_cold)} voltage point(s) haven't completed the cold check yet. "
                    "Continue the scan to verify cool-GPU stability."
                ),
            })
        crashes = scan.get("crashes", [])
        if crashes:
            suggestions.append({
                "priority": "info",
                "topic": "crashes",
                "message": (
                    f"{len(crashes)} crash/freeze/driver-reset event(s) were recorded during scanning. "
                    "This is normal while finding limits; GpuCurveLab marks those clocks as unstable."
                ),
            })

    if curve.get("pending_guard"):
        warnings.append(
            "gpu-curve.txt has pending=True (the 60s crash guard is active or the PC shut down within 60s of the last apply)."
        )
    if curve.get("note"):
        warnings.append(f"Guard note in gpu-curve.txt: {curve['note']}")

    other_tuners = info.get("other_tuners", "")
    if other_tuners and "none" not in other_tuners.lower():
        warnings.append(
            f"Other tuning tool(s) reported running: {other_tuners}. Set their core/memory offsets to 0 to avoid wiping GpuCurveLab's curve."
        )

    if picks.get("same_speed"):
        ss = picks["same_speed"]
        suggestions.append({
            "priority": "high",
            "topic": "same_speed",
            "message": (
                f"Safe default — Same speed, less power: {ss['mhz']} MHz @ {ss['mv']} mV "
                f"(proven {ss['proven_mhz']} MHz, margin {margin} MHz, est. power {ss.get('estimated_power_change_pct', 0):+.1f}%)."
            ),
        })
    if picks.get("best_efficiency"):
        be = picks["best_efficiency"]
        suggestions.append({
            "priority": "medium",
            "topic": "best_efficiency",
            "message": (
                f"Best efficiency knee: {be['mhz']} MHz @ {be['mv']} mV "
                f"({be['mhz_per_mv']} MHz/mV, proven {be['proven_mhz']} MHz, est. power {be.get('estimated_power_change_pct', 0):+.1f}%)."
            ),
        })
    if picks.get("max_oc"):
        mo = picks["max_oc"]
        suggestions.append({
            "priority": "info",
            "topic": "max_oc",
            "message": (
                f"Max OC: {mo['mhz']} MHz @ {mo['mv']} mV "
                f"(proven {mo['proven_mhz']} MHz, margin {margin} MHz, est. power {mo.get('estimated_power_change_pct', 0):+.1f}%)."
            ),
        })

    if curve.get("applied") and not curve.get("auto_reapply"):
        suggestions.append({
            "priority": "low",
            "topic": "reapply",
            "message": "A curve is applied, but 'Reapply at startup / wake' is off. Enable it once you've confirmed stability in games so it survives reboots/sleep.",
        })

    if mem.get("exists") and mem.get("lowest_slow_mhz", 0) > 0:
        suggestions.append({
            "priority": "info",
            "topic": "memory",
            "message": (
                f"Memory scan detected bandwidth regression starting at +{mem['lowest_slow_mhz']} MHz (GDDR error correction). "
                "Stay below that offset rather than chasing the highest non-crashing clock."
            ),
        })

    return {
        "data_dir": str(data_dir),
        "gpu_name": info.get("gpu_name", "unknown"),
        "current_curve": curve,
        "power_limit": power,
        "margin_used_mhz": margin,
        "picks": picks,
        "game_clocks": scan.get("game_clocks", []),
        "warnings": warnings,
        "suggestions": suggestions,
    }


def list_data_files(data_dir: Path) -> Dict[str, Any]:
    if not data_dir.exists():
        return {"exists": False, "data_dir": str(data_dir), "files": []}
    files = []
    for p in sorted(data_dir.iterdir()):
        if p.is_file():
            st = p.stat()
            files.append({"name": p.name, "size_bytes": st.st_size})
    return {"exists": True, "data_dir": str(data_dir), "files": files}


# ---------------------------------------------------------------------------
# Windows exe runner (--cli JSON bridge + legacy flags)
# ---------------------------------------------------------------------------

def run_cli(
    exe_path: Optional[Path],
    cli_cmd: str,
    cli_args: Optional[List[str]] = None,
    timeout: Optional[int] = 120,
    background: bool = False,
) -> Dict[str, Any]:
    if platform.system() != "Windows":
        return {
            "ok": False,
            "command": cli_cmd,
            "error": (
                f"CLI command '{cli_cmd}' requires Windows with GpuCurveLab.exe and an NVIDIA RTX GPU "
                f"(current OS: {platform.system()}). All read/analyze/settings/overlay tools work on any OS."
            ),
        }
    if exe_path is None or not exe_path.is_file():
        return {
            "ok": False,
            "command": cli_cmd,
            "error": "GpuCurveLab.exe not found. Set GPUCURVELAB_EXE or pass --exe pointing to GpuCurveLab.exe.",
        }

    tmp_fd, tmp_name = tempfile.mkstemp(prefix="gcl_mcp_", suffix=".json")
    os.close(tmp_fd)
    tmp_path = Path(tmp_name)
    full_args = [str(exe_path), "--cli", cli_cmd, "--out", str(tmp_path)] + (cli_args or [])

    try:
        if background:
            # Detach stdio pipes so the child never corrupts the MCP JSON-RPC stream.
            proc = subprocess.Popen(
                full_args,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                close_fds=True,
            )
            return {
                "ok": True,
                "command": cli_cmd,
                "background": True,
                "pid": proc.pid,
                "result_file": str(tmp_path),
            }
        if cli_cmd in ("scan", "mem-scan") and timeout is not None:
            proc_p = subprocess.Popen(full_args, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
            try:
                _stdout, stderr = proc_p.communicate(timeout=timeout)
            except subprocess.TimeoutExpired:
                # Signal clean stop instead of killing mid-step with a test clock on the GPU.
                run_cli(exe_path, "stop-scan", timeout=15)
                try:
                    _stdout, stderr = proc_p.communicate(timeout=45)
                except subprocess.TimeoutExpired:
                    proc_p.terminate()
                    return {"ok": False, "command": cli_cmd, "error": f"Command timed out after {timeout}s and did not stop cleanly within 45s."}
                raw = _read_text(tmp_path)
                if raw:
                    try:
                        parsed = json.loads(raw)
                        parsed["returncode"] = proc_p.returncode
                        parsed["timed_out"] = True
                        return parsed
                    except json.JSONDecodeError:
                        pass
                return {"ok": False, "command": cli_cmd, "timed_out": True, "error": f"Scan timed out after {timeout}s and was asked to stop cleanly."}
            rc = proc_p.returncode
        else:
            proc = subprocess.run(full_args, capture_output=True, text=True, timeout=timeout)
            rc = proc.returncode
            stderr = proc.stderr
        raw = _read_text(tmp_path)
        if raw:
            try:
                parsed = json.loads(raw)
                parsed["returncode"] = rc
                return parsed
            except json.JSONDecodeError:
                pass
        return {
            "ok": rc == 0,
            "command": cli_cmd,
            "returncode": rc,
            "raw_output": raw or "",
            "stderr": (stderr or "")[-2000:],
        }
    except subprocess.TimeoutExpired:
        return {"ok": False, "command": cli_cmd, "error": f"Command timed out after {timeout}s."}
    except OSError as exc:
        return {"ok": False, "command": cli_cmd, "error": str(exc)}
    finally:
        if not background:
            try:
                tmp_path.unlink(missing_ok=True)
            except OSError:
                pass


def run_gpucurvelab_legacy(action: str, exe_path: Optional[Path]) -> Dict[str, Any]:
    allowed = {
        "info": ["--info"],
        "writetest": ["--writetest"],
        "picktest": ["--picktest"],
        "reapply": ["--reapply"],
        "launch_gui": ["--noupdate"],
        "launch_tray": ["--tray", "--noupdate"],
        "launch_dryscan": ["--dryscan", "--noupdate"],
    }
    if action not in allowed:
        return {"ok": False, "error": f"Unknown action '{action}'. Allowed: {', '.join(sorted(allowed))}"}
    if platform.system() != "Windows":
        return {
            "ok": False,
            "error": (
                f"Action '{action}' requires Windows with GpuCurveLab.exe and an NVIDIA RTX GPU "
                f"(current OS: {platform.system()}). Data reading and analysis tools work on any OS."
            ),
        }
    if exe_path is None or not exe_path.is_file():
        return {
            "ok": False,
            "error": "GpuCurveLab.exe not found. Set GPUCURVELAB_EXE or pass --exe pointing to GpuCurveLab.exe.",
        }

    args = [str(exe_path)] + allowed[action]
    try:
        if action.startswith("launch_"):
            subprocess.Popen(
                args,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                close_fds=True,
            )
            return {"ok": True, "action": action, "command": args, "launched": True}
        proc = subprocess.run(args, capture_output=True, text=True, timeout=120)
        return {
            "ok": proc.returncode == 0,
            "action": action,
            "command": args,
            "returncode": proc.returncode,
            "stdout": proc.stdout[-4000:],
            "stderr": proc.stderr[-4000:],
        }
    except subprocess.TimeoutExpired:
        return {"ok": False, "action": action, "error": "Command timed out after 120s."}
    except OSError as exc:
        return {"ok": False, "action": action, "error": str(exc)}


# ---------------------------------------------------------------------------
# MCP Tools, Resources, Prompts definitions
# ---------------------------------------------------------------------------

TOOLS: List[Dict[str, Any]] = [
    # --- Read & Analyze (any OS) ---
    {
        "name": "get_status",
        "description": "Overview of GpuCurveLab state: active curve/offsets, GPU info summary, profile summary, power limit, settings, and data folder files.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "get_profile",
        "description": "Read profile.txt: stock GPU clocks, voltages, power, temperatures, load %, and limiting factors across Idle/Light/Medium/Full/Heavy phases.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "get_scan_results",
        "description": "Parse scan-journal.txt (or scan-journal-dry.txt) into per-voltage proven/pass/fail/limit/cold-check results, crashes, and measured game clocks.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "dry_run": {"type": "boolean", "default": False},
                "margin_mhz": {"type": "integer", "description": "Optional safety margin override (15-105 MHz)."},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "get_recommendations",
        "description": "Compute Same speed, Best efficiency, and Max OC picks with estimated power change, warnings, and tuning suggestions.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "margin_mhz": {"type": "integer", "description": "Optional safety margin override (15-105 MHz)."},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "get_memory_scan",
        "description": "Read mem-journal.txt (or mem-journal-dry.txt) for VRAM bandwidth, errors, slowdowns, and confirmed offset.",
        "inputSchema": {
            "type": "object",
            "properties": {"dry_run": {"type": "boolean", "default": False}},
            "additionalProperties": False,
        },
    },
    {
        "name": "get_gpu_info",
        "description": "Read gpu-info.txt report (optionally with full raw text).",
        "inputSchema": {
            "type": "object",
            "properties": {"include_raw": {"type": "boolean", "default": False}},
            "additionalProperties": False,
        },
    },
    {
        "name": "get_reapply_log",
        "description": "Read latest entries of gpu-reapply.log.",
        "inputSchema": {
            "type": "object",
            "properties": {"tail": {"type": "integer", "default": 30}},
            "additionalProperties": False,
        },
    },
    {
        "name": "get_load_test_results",
        "description": "Read load-test.txt results (stress test / benchmark / compare with stock).",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "compare_margins",
        "description": "Compare how Same speed, Best efficiency, and Max OC picks change across safety margins (e.g. 15, 30, 45, 60 MHz).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "margins_mhz": {"type": "array", "items": {"type": "integer"}, "default": [15, 30, 45, 60]},
            },
            "additionalProperties": False,
        },
    },
    # --- Settings, Overlay & Journal management (any OS) ---
    {
        "name": "get_settings",
        "description": "Read settings.txt (voltage range, step, margin, core/memory tuning).",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "update_settings",
        "description": "Update settings.txt with the same range/grid validation as GpuCurveLab (voltage range, step, safety margin, point editor, core/memory tuning).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "margin_mhz": {"type": "integer"},
                "max_above_stock_mhz": {"type": "integer"},
                "below_usual_mv": {"type": "integer"},
                "scan_from_mv": {"type": "integer"},
                "scan_to_mv": {"type": "integer"},
                "step_mv": {"type": "integer"},
                "point_editor_enabled": {"type": "boolean"},
                "core_step_mhz": {"type": "integer"},
                "core_max_below_mhz": {"type": "integer"},
                "core_step_seconds": {"type": "integer"},
                "core_confirm_seconds": {"type": "integer"},
                "mem_start_mhz": {"type": "integer"},
                "mem_max_mhz": {"type": "integer"},
                "mem_coarse_mhz": {"type": "integer"},
                "mem_fine_mhz": {"type": "integer"},
                "mem_margin_mhz": {"type": "integer"},
                "mem_coarse_seconds": {"type": "integer"},
                "mem_step_seconds": {"type": "integer"},
                "mem_confirm_seconds": {"type": "integer"},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "get_overlay_settings",
        "description": "Read overlay.txt settings for the in-game overlay.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "update_overlay_settings",
        "description": "Update key=value pairs in overlay.txt (e.g. enabled, position, interval, font, fontsize, opacity).",
        "inputSchema": {
            "type": "object",
            "properties": {"settings": {"type": "object"}},
            "required": ["settings"],
            "additionalProperties": False,
        },
    },
    {
        "name": "reset_scan_journal",
        "description": "Back up and clear scan-journal.txt (requires confirm=true).",
        "inputSchema": {
            "type": "object",
            "properties": {"confirm": {"type": "boolean", "default": False}},
            "required": ["confirm"],
            "additionalProperties": False,
        },
    },
    {
        "name": "reset_memory_journal",
        "description": "Back up and clear mem-journal.txt (requires confirm=true).",
        "inputSchema": {
            "type": "object",
            "properties": {"confirm": {"type": "boolean", "default": False}},
            "required": ["confirm"],
            "additionalProperties": False,
        },
    },
    # --- Full Windows hardware control (via GpuCurveLab.exe --cli) ---
    {
        "name": "get_live_telemetry",
        "description": "Read live GPU sensors from NVML + NVAPI on Windows (clocks, voltage, temp, mem temp, power, load, throttle reasons, offsets, outside changes).",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "read_gpu_curve",
        "description": "Read all live voltage/frequency curve points from NVAPI on Windows.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "apply_curve",
        "description": "Apply a flat undervolt/OC curve on Windows. Checks scan proofs unless force=true and confirm_untested=true. Supports point-editor lowered overrides.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "mv": {"type": "integer", "description": "Target voltage in mV."},
                "mhz": {"type": "integer", "description": "Target clock in MHz."},
                "margin_mhz": {"type": "integer", "description": "Safety margin (default from settings.txt)."},
                "lowered": {"type": "object", "description": "Optional point-editor overrides {mv: max_mhz}."},
                "auto_reapply": {"type": "boolean", "description": "Optionally set auto_reapply in gpu-curve.txt."},
                "force": {"type": "boolean", "default": False, "description": "Allow applying even if not proven by scan (also requires confirm_untested=true)."},
                "confirm_untested": {"type": "boolean", "default": False, "description": "Explicit user confirmation required when force=true."},
            },
            "required": ["mv", "mhz"],
            "additionalProperties": False,
        },
    },
    {
        "name": "apply_pick",
        "description": "Apply one of the 3 computed scan recommendations ('same_speed', 'best_efficiency', or 'max_oc') directly on Windows.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "pick": {"type": "string", "enum": ["same_speed", "best_efficiency", "max_oc"]},
                "margin_mhz": {"type": "integer", "description": "Optional safety margin override (15-105 MHz)."},
                "auto_reapply": {"type": "boolean", "description": "Optionally enable/disable startup reapply task."},
            },
            "required": ["pick"],
            "additionalProperties": False,
        },
    },
    {
        "name": "set_curve_point",
        "description": "Point editor helper: lower a single voltage point (mV -> max MHz) on the currently active flat curve and re-apply it on Windows. Pass max_mhz=0 to remove that override.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "mv": {"type": "integer"},
                "max_mhz": {"type": "integer"},
            },
            "required": ["mv", "max_mhz"],
            "additionalProperties": False,
        },
    },
    {
        "name": "clear_lowered_points",
        "description": "Remove all point-editor lowered overrides from the currently active flat curve and re-apply it on Windows.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "apply_manual_oc",
        "description": "Apply a manual core offset (-500..+500 MHz) and optional memory offset (-1000..+3000 MHz) on Windows. Untested: requires confirm_untested=true (and confirm_above_300mhz=true if core_offset_mhz > 300).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "core_offset_mhz": {"type": "integer"},
                "mem_offset_mhz": {"type": "integer"},
                "auto_reapply": {"type": "boolean"},
                "confirm_untested": {"type": "boolean", "default": False, "description": "Explicit user confirmation that manual overclocks are untested and can crash the GPU."},
                "confirm_above_300mhz": {"type": "boolean", "default": False, "description": "Extra explicit confirmation required when core_offset_mhz > 300 MHz."},
            },
            "required": ["core_offset_mhz"],
            "additionalProperties": False,
        },
    },
    {
        "name": "set_memory_offset",
        "description": "Set the GPU memory clock offset (-1000..+3000 MHz) on Windows.",
        "inputSchema": {
            "type": "object",
            "properties": {"mem_offset_mhz": {"type": "integer"}},
            "required": ["mem_offset_mhz"],
            "additionalProperties": False,
        },
    },
    {
        "name": "set_power_limit",
        "description": "Query, set (watts), or reset (default=true) the GPU power limit on Windows.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "watts": {"type": "integer"},
                "default": {"type": "boolean", "default": False},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "reset_to_stock",
        "description": "Reset core curve, clock locks, memory offset (and optionally power limit) back to stock on Windows.",
        "inputSchema": {
            "type": "object",
            "properties": {"keep_power_limit": {"type": "boolean", "default": False}},
            "additionalProperties": False,
        },
    },
    {
        "name": "set_reapply_task",
        "description": "Enable, disable, or inspect the 'Reapply at startup / wake' Windows scheduled task.",
        "inputSchema": {
            "type": "object",
            "properties": {"mode": {"type": "string", "enum": ["status", "enable", "disable"], "default": "status"}},
            "additionalProperties": False,
        },
    },
    {
        "name": "set_tray_task",
        "description": "Enable, disable, or inspect the 'Start with Windows, in the tray' scheduled task.",
        "inputSchema": {
            "type": "object",
            "properties": {"mode": {"type": "string", "enum": ["status", "enable", "disable"], "default": "status"}},
            "additionalProperties": False,
        },
    },
    {
        "name": "export_backup",
        "description": "Export profile, scan results, and settings to a .gpulab backup file on Windows.",
        "inputSchema": {
            "type": "object",
            "properties": {"path": {"type": "string"}},
            "required": ["path"],
            "additionalProperties": False,
        },
    },
    {
        "name": "import_backup",
        "description": "Import a .gpulab backup file for the same physical GPU on Windows (keeps previous files in before-import-*).",
        "inputSchema": {
            "type": "object",
            "properties": {"path": {"type": "string"}},
            "required": ["path"],
            "additionalProperties": False,
        },
    },
    {
        "name": "run_profile",
        "description": "Run 'Profile my GPU' (Idle/Light/Medium/Full/Heavy) headlessly on Windows.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "dry_run": {"type": "boolean", "default": False},
                "background": {"type": "boolean", "default": True},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "run_scan",
        "description": "Start or continue the core auto-tuner scan headlessly on Windows (can take 1-1.5 hours; background=true recommended).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "dry_run": {"type": "boolean", "default": False},
                "background": {"type": "boolean", "default": True},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "run_memory_scan",
        "description": "Start or continue the memory overclock scan (beta) headlessly on Windows.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "dry_run": {"type": "boolean", "default": False},
                "background": {"type": "boolean", "default": True},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "stop_scan",
        "description": "Cleanly stop a running headless core or memory scan started via MCP on Windows (writes STOP to the journal and resets to stock without marking the step as FAIL).",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "get_scan_progress",
        "description": "Read live status files and latest journal open step for core and/or memory scans.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "kind": {"type": "string", "enum": ["all", "core", "memory"], "default": "all"},
                "dry_run": {"type": "boolean", "default": False},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "get_task_result",
        "description": "Check the JSON result file returned by a background run_profile, run_scan, or run_memory_scan call.",
        "inputSchema": {
            "type": "object",
            "properties": {"result_file": {"type": "string"}},
            "required": ["result_file"],
            "additionalProperties": False,
        },
    },
    {
        "name": "toggle_overlay",
        "description": "Quickly turn the in-game overlay on or off in overlay.txt (the overlay renders while GpuCurveLab is open in GUI or tray mode).",
        "inputSchema": {
            "type": "object",
            "properties": {"enabled": {"type": "boolean"}},
            "required": ["enabled"],
            "additionalProperties": False,
        },
    },
    {
        "name": "run_load_test",
        "description": "Run GpuCurveLab's 3D load test headlessly on Windows: 'benchmark', 'stress' (timed), or 'compare' (stock vs applied setting).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "kind": {"type": "string", "enum": ["benchmark", "stress", "compare"], "default": "benchmark"},
                "seconds": {"type": "integer", "default": 60, "description": "Duration for stress test in seconds."},
                "windowed": {"type": "boolean", "default": True},
                "background": {"type": "boolean", "default": True},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "check_updates",
        "description": "Check GitHub for newer releases of GpuCurveLab via GpuCurveLab.exe --cli check-updates.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "get_pawnio_status",
        "description": "Check whether PawnIO (CPU sensor driver for the overlay) is installed on Windows.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "install_pawnio",
        "description": "Download and install PawnIO on Windows for CPU temperature/power readings in the overlay.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "run_gpucurvelab",
        "description": "Run built-in GpuCurveLab.exe flags on Windows: info, writetest, picktest, reapply, launch_gui, launch_tray, launch_dryscan.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "action": {
                    "type": "string",
                    "enum": ["info", "writetest", "picktest", "reapply", "launch_gui", "launch_tray", "launch_dryscan"],
                },
            },
            "required": ["action"],
            "additionalProperties": False,
        },
    },
]

RESOURCES: List[Dict[str, Any]] = [
    {"uri": "gpucurvelab://status", "name": "Lab Status", "description": "Current GpuCurveLab status snapshot (JSON).", "mimeType": "application/json"},
    {"uri": "gpucurvelab://profile", "name": "GPU Profile", "description": "Parsed profile.txt (JSON).", "mimeType": "application/json"},
    {"uri": "gpucurvelab://recommendations", "name": "Tuning Recommendations", "description": "Picks, warnings, and suggestions (JSON).", "mimeType": "application/json"},
    {"uri": "gpucurvelab://settings", "name": "Lab Settings", "description": "Parsed settings.txt (JSON).", "mimeType": "application/json"},
    {"uri": "gpucurvelab://raw/gpu-info.txt", "name": "Raw gpu-info.txt", "description": "Raw read-only GPU report.", "mimeType": "text/plain"},
]

PROMPTS: List[Dict[str, Any]] = [
    {
        "name": "analyze_my_gpu",
        "description": "Inspect GpuCurveLab profile, scan results, and active curve, then explain the best undervolt/OC choice and any risks.",
        "arguments": [
            {"name": "goal", "description": "Goal: quiet/cool, balanced, or max performance.", "required": False},
        ],
    },
    {
        "name": "troubleshoot_instability",
        "description": "Diagnose crashes, driver resets, reapply guard trips, or outside tuning tool conflicts from GpuCurveLab logs and journals.",
        "arguments": [],
    },
    {
        "name": "full_tuning_wizard",
        "description": "Walk through profiling, configuring scan options, running the scan, picking the best curve, enabling reapply, and verifying stability.",
        "arguments": [
            {"name": "goal", "description": "Target: quiet/cool, balanced, or max performance.", "required": False},
        ],
    },
]


class GpuCurveLabMCPServer:
    def __init__(self, data_dir: Path, exe_path: Optional[Path] = None) -> None:
        self.data_dir = data_dir
        self.exe_path = exe_path

    def _call_tool(self, name: str, args: Dict[str, Any]) -> Dict[str, Any]:
        # Read / analyze
        if name == "get_status":
            return {
                "platform": platform.system(),
                "exe_path": str(self.exe_path) if self.exe_path else None,
                "exe_available": bool(self.exe_path and self.exe_path.is_file()),
                "files": list_data_files(self.data_dir),
                "current_curve": parse_curve_store(self.data_dir),
                "power_limit": parse_power_limit(self.data_dir),
                "settings": parse_settings(self.data_dir),
                "profile_summary": {k: v for k, v in parse_profile(self.data_dir).items() if k != "phases"},
                "gpu_info_summary": parse_gpu_info(self.data_dir),
            }
        if name == "get_profile":
            return parse_profile(self.data_dir)
        if name == "get_scan_results":
            dry = bool(args.get("dry_run", False))
            settings = parse_settings(self.data_dir)
            m_arg = args.get("margin_mhz")
            margin = clamp_margin(int(m_arg)) if m_arg is not None else settings["margin_mhz"]
            scan = parse_scan_journal(self.data_dir, dry_run=dry)
            if not scan.get("exists"):
                return scan
            pts = scan["points"]
            return {
                "exists": True,
                "file": scan["file"],
                "line_count": scan["line_count"],
                "event_counts": scan["event_counts"],
                "last_options": scan["last_options"],
                "open_step": scan["open_step"],
                "crashes": scan["crashes"],
                "game_clocks": scan["game_clocks"],
                "margin_used_mhz": margin,
                "points": [serialize_point(p, margin, pts) for p in pts],
            }
        if name == "get_recommendations":
            m_arg = args.get("margin_mhz")
            return generate_recommendations(self.data_dir, margin_override=int(m_arg) if m_arg is not None else None)
        if name == "get_memory_scan":
            return parse_mem_journal(self.data_dir, dry_run=bool(args.get("dry_run", False)))
        if name == "get_gpu_info":
            res = parse_gpu_info(self.data_dir)
            if args.get("include_raw"):
                res["raw"] = _read_text(self.data_dir / "gpu-info.txt")
            return res
        if name == "get_reapply_log":
            return parse_reapply_log(self.data_dir, tail=_try_int(args.get("tail"), 30))
        if name == "get_load_test_results":
            return parse_load_test_results(self.data_dir)
        if name == "compare_margins":
            raw_margins = args.get("margins_mhz") or [15, 30, 45, 60]
            profile = parse_profile(self.data_dir)
            scan = parse_scan_journal(self.data_dir)
            pts = scan.get("points", []) if scan.get("exists") else []
            out = []
            for m in raw_margins:
                cm = clamp_margin(_try_int(m, DEFAULT_MARGIN_MHZ))
                out.append({"margin_mhz": cm, "picks": compute_picks(pts, profile, cm)})
            return {"comparisons": out}

        # Settings, overlay & journals
        if name == "get_settings":
            return parse_settings(self.data_dir)
        if name == "update_settings":
            return update_settings(self.data_dir, args)
        if name == "get_overlay_settings":
            return parse_overlay_settings(self.data_dir)
        if name == "update_overlay_settings":
            return update_overlay_settings(self.data_dir, args.get("settings") or {})
        if name == "reset_scan_journal":
            if not args.get("confirm", False):
                return {"ok": False, "error": "Refusing to reset journal without confirm=true."}
            if platform.system() == "Windows" and self.exe_path is not None and self.exe_path.is_file():
                return run_cli(self.exe_path, "reset-journal", ["--kind", "scan"])
            return reset_journal_file(self.data_dir, "scan-journal.txt", True)
        if name == "reset_memory_journal":
            if not args.get("confirm", False):
                return {"ok": False, "error": "Refusing to reset journal without confirm=true."}
            if platform.system() == "Windows" and self.exe_path is not None and self.exe_path.is_file():
                return run_cli(self.exe_path, "reset-journal", ["--kind", "memory"])
            return reset_journal_file(self.data_dir, "mem-journal.txt", True)

        # Windows hardware control (--cli)
        if name == "get_live_telemetry":
            return run_cli(self.exe_path, "live")
        if name == "read_gpu_curve":
            return run_cli(self.exe_path, "curve-read")
        if name == "apply_curve":
            mv = _try_int(args.get("mv"))
            mhz = _try_int(args.get("mhz"))
            if mv <= 0 or mhz <= 0:
                return {"ok": False, "command": "apply-curve", "error": "mv and mhz must be positive integers."}
            cli_args = ["--mv", str(mv), "--mhz", str(mhz)]
            if args.get("margin_mhz") is not None:
                cli_args += ["--margin", str(clamp_margin(_try_int(args["margin_mhz"])))]
            lowered = args.get("lowered")
            if isinstance(lowered, dict) and lowered:
                pairs = [f"{_try_int(k)}:{_try_int(v)}" for k, v in lowered.items() if _try_int(k) > 0 and _try_int(v) > 0]
                if pairs:
                    cli_args += ["--lowered", ",".join(pairs)]
            if args.get("auto_reapply") is True:
                cli_args.append("--auto")
            elif args.get("auto_reapply") is False:
                cli_args.append("--no-auto")
            if args.get("force"):
                if not args.get("confirm_untested"):
                    return {
                        "ok": False,
                        "command": "apply-curve",
                        "error": (
                            "force=true applies an untested clock that can crash the GPU or freeze the PC. "
                            "Ask the user to confirm and pass confirm_untested=true."
                        ),
                    }
                cli_args += ["--force", "--confirm"]
            return run_cli(self.exe_path, "apply-curve", cli_args)
        if name == "apply_pick":
            pick_name = str(args.get("pick", ""))
            if pick_name not in ("same_speed", "best_efficiency", "max_oc"):
                return {"ok": False, "error": "pick must be 'same_speed', 'best_efficiency', or 'max_oc'."}
            m_arg = args.get("margin_mhz")
            rec = generate_recommendations(self.data_dir, margin_override=int(m_arg) if m_arg is not None else None)
            chosen = (rec.get("picks") or {}).get(pick_name)
            if not chosen:
                return {"ok": False, "error": f"No proven '{pick_name}' pick is available yet for margin {rec.get('margin_used_mhz')} MHz."}
            apply_args: Dict[str, Any] = {
                "mv": chosen["mv"],
                "mhz": chosen["mhz"],
                "margin_mhz": rec["margin_used_mhz"],
            }
            if args.get("auto_reapply") is not None:
                apply_args["auto_reapply"] = bool(args["auto_reapply"])
            res = self._call_tool("apply_curve", apply_args)
            res["pick"] = pick_name
            res["chosen"] = chosen
            return res
        if name == "set_curve_point":
            curve = parse_curve_store(self.data_dir)
            if curve.get("mode") != "curve" or curve.get("mv", 0) <= 0 or curve.get("mhz", 0) <= 0:
                return {"ok": False, "error": "No flat undervolt/OC curve is currently active in gpu-curve.txt."}
            mv = _try_int(args.get("mv"))
            max_mhz = _try_int(args.get("max_mhz"))
            if mv <= 0:
                return {"ok": False, "error": "mv must be a positive integer."}
            lowered = dict(curve.get("lowered_points_mv_to_mhz") or {})
            if max_mhz <= 0:
                lowered.pop(mv, None)
            else:
                lowered[mv] = max_mhz
            return self._call_tool("apply_curve", {
                "mv": curve["mv"],
                "mhz": curve["mhz"],
                "margin_mhz": curve["margin_mhz"],
                "lowered": lowered,
            })
        if name == "clear_lowered_points":
            curve = parse_curve_store(self.data_dir)
            if curve.get("mode") != "curve" or curve.get("mv", 0) <= 0 or curve.get("mhz", 0) <= 0:
                return {"ok": False, "error": "No flat undervolt/OC curve is currently active in gpu-curve.txt."}
            return self._call_tool("apply_curve", {
                "mv": curve["mv"],
                "mhz": curve["mhz"],
                "margin_mhz": curve["margin_mhz"],
                "lowered": {},
            })
        if name == "apply_manual_oc":
            core_mhz = _try_int(args.get("core_offset_mhz"))
            if core_mhz < -500 or core_mhz > 500:
                return {"ok": False, "command": "apply-manual", "error": f"core_offset_mhz ({core_mhz}) must be within -500 .. +500 MHz."}
            has_mem = args.get("mem_offset_mhz") is not None
            mem_mhz = _try_int(args.get("mem_offset_mhz")) if has_mem else 0
            if has_mem and (mem_mhz < -1000 or mem_mhz > 3000):
                return {"ok": False, "command": "apply-manual", "error": f"mem_offset_mhz ({mem_mhz}) must be within -1000 .. +3000 MHz."}
            if not args.get("confirm_untested"):
                return {
                    "ok": False,
                    "command": "apply-manual",
                    "error": (
                        "Manual overclocks are untested by the scan and can crash the GPU or freeze the PC. "
                        "Ask the user to confirm and pass confirm_untested=true."
                    ),
                }
            if core_mhz > 300 and not args.get("confirm_above_300mhz"):
                return {
                    "ok": False,
                    "command": "apply-manual",
                    "error": (
                        f"Setting the core to +{core_mhz} MHz exceeds +300 MHz. Most GPUs crash far below that: "
                        "the screen goes black or the PC freezes. Save your work first and pass confirm_above_300mhz=true."
                    ),
                }
            cli_args = ["--core-mhz", str(core_mhz), "--confirm"]
            if core_mhz > 300:
                cli_args.append("--confirm-high-oc")
            if has_mem:
                cli_args += ["--mem-mhz", str(mem_mhz)]
            if args.get("auto_reapply") is True:
                cli_args.append("--auto")
            elif args.get("auto_reapply") is False:
                cli_args.append("--no-auto")
            return run_cli(self.exe_path, "apply-manual", cli_args)
        if name == "set_memory_offset":
            mem_mhz = _try_int(args.get("mem_offset_mhz"))
            if mem_mhz < -1000 or mem_mhz > 3000:
                return {"ok": False, "command": "apply-memory", "error": f"mem_offset_mhz ({mem_mhz}) must be within -1000 .. +3000 MHz."}
            return run_cli(self.exe_path, "apply-memory", ["--mem-mhz", str(mem_mhz)])
        if name == "set_power_limit":
            cli_args = []
            if args.get("default"):
                cli_args.append("--default")
            elif args.get("watts") is not None:
                cli_args += ["--watts", str(_try_int(args["watts"]))]
            return run_cli(self.exe_path, "power-limit", cli_args)
        if name == "reset_to_stock":
            cli_args = ["--keep-power"] if args.get("keep_power_limit") else []
            return run_cli(self.exe_path, "reset-stock", cli_args)
        if name == "set_reapply_task":
            mode = str(args.get("mode", "status"))
            cli_args = ["--enable"] if mode == "enable" else (["--disable"] if mode == "disable" else ["--status"])
            return run_cli(self.exe_path, "reapply-task", cli_args)
        if name == "set_tray_task":
            mode = str(args.get("mode", "status"))
            cli_args = ["--enable"] if mode == "enable" else (["--disable"] if mode == "disable" else ["--status"])
            return run_cli(self.exe_path, "tray-task", cli_args)
        if name == "export_backup":
            return run_cli(self.exe_path, "export", ["--path", str(args.get("path", ""))])
        if name == "import_backup":
            return run_cli(self.exe_path, "import", ["--path", str(args.get("path", ""))])
        if name == "run_profile":
            cli_args = ["--dryrun"] if args.get("dry_run") else []
            bg = bool(args.get("background", True))
            return run_cli(self.exe_path, "profile", cli_args, timeout=900, background=bg)
        if name == "run_scan":
            status_file = self.data_dir / "mcp-scan-status.txt"
            cli_args = ["--status-file", str(status_file)]
            if args.get("dry_run"):
                cli_args.append("--dryrun")
            bg = bool(args.get("background", True))
            res = run_cli(self.exe_path, "scan", cli_args, timeout=None, background=bg)
            if res.get("ok"):
                res["status_file"] = str(status_file)
            return res
        if name == "run_memory_scan":
            status_file = self.data_dir / "mcp-mem-status.txt"
            cli_args = ["--status-file", str(status_file)]
            if args.get("dry_run"):
                cli_args.append("--dryrun")
            bg = bool(args.get("background", True))
            res = run_cli(self.exe_path, "mem-scan", cli_args, timeout=None, background=bg)
            if res.get("ok"):
                res["status_file"] = str(status_file)
            return res
        if name == "stop_scan":
            return run_cli(self.exe_path, "stop-scan")
        if name == "get_scan_progress":
            kind = str(args.get("kind", "all"))
            dry = bool(args.get("dry_run", False))
            out: Dict[str, Any] = {"ok": True}
            if kind in ("all", "core"):
                sf = self.data_dir / "mcp-scan-status.txt"
                scan = parse_scan_journal(self.data_dir, dry_run=dry)
                out["core"] = {
                    "status_text": (_read_text(sf) or "").strip(),
                    "status_file_exists": sf.is_file(),
                    "journal_exists": scan.get("exists", False),
                    "open_step": scan.get("open_step"),
                    "line_count": scan.get("line_count", 0),
                }
            if kind in ("all", "memory"):
                mf = self.data_dir / "mcp-mem-status.txt"
                mem = parse_mem_journal(self.data_dir, dry_run=dry)
                out["memory"] = {
                    "status_text": (_read_text(mf) or "").strip(),
                    "status_file_exists": mf.is_file(),
                    "journal_exists": mem.get("exists", False),
                    "open_step": mem.get("open_step"),
                    "line_count": mem.get("line_count", 0),
                }
            return out
        if name == "get_task_result":
            rf = Path(str(args.get("result_file", "")))
            if not rf.is_file():
                return {"ok": False, "finished": False, "error": f"Result file not found: {rf}"}
            raw = _read_text(rf) or ""
            if not raw.strip():
                return {"ok": True, "finished": False, "result_file": str(rf)}
            try:
                return {"ok": True, "finished": True, "result": json.loads(raw)}
            except json.JSONDecodeError:
                return {"ok": False, "finished": True, "raw": raw}
        if name == "toggle_overlay":
            return update_overlay_settings(self.data_dir, {"enabled": bool(args.get("enabled", False))})
        if name == "run_load_test":
            kind = str(args.get("kind", "benchmark"))
            if kind not in ("benchmark", "stress", "compare"):
                return {"ok": False, "error": "kind must be 'benchmark', 'stress', or 'compare'."}
            cli_args = ["--kind", kind, "--seconds", str(max(10, _try_int(args.get("seconds"), 60)))]
            if args.get("windowed", True):
                cli_args.append("--windowed")
            bg = bool(args.get("background", True))
            return run_cli(self.exe_path, "load-test", cli_args, timeout=1800, background=bg)
        if name == "check_updates":
            return run_cli(self.exe_path, "check-updates")
        if name == "get_pawnio_status":
            return run_cli(self.exe_path, "pawnio-status")
        if name == "install_pawnio":
            return run_cli(self.exe_path, "pawnio-install", timeout=300)
        if name == "run_gpucurvelab":
            return run_gpucurvelab_legacy(str(args.get("action", "")), self.exe_path)

        raise KeyError(f"Unknown tool: {name}")

    def _read_resource(self, uri: str) -> Tuple[str, str]:
        if uri == "gpucurvelab://status":
            return "application/json", json.dumps(self._call_tool("get_status", {}), indent=2, ensure_ascii=False)
        if uri == "gpucurvelab://profile":
            return "application/json", json.dumps(parse_profile(self.data_dir), indent=2, ensure_ascii=False)
        if uri == "gpucurvelab://recommendations":
            return "application/json", json.dumps(generate_recommendations(self.data_dir), indent=2, ensure_ascii=False)
        if uri == "gpucurvelab://settings":
            return "application/json", json.dumps(parse_settings(self.data_dir), indent=2, ensure_ascii=False)
        if uri == "gpucurvelab://raw/gpu-info.txt":
            raw = _read_text(self.data_dir / "gpu-info.txt")
            if raw is None:
                raise FileNotFoundError("gpu-info.txt not found")
            return "text/plain", raw
        raise FileNotFoundError(f"Unknown resource URI: {uri}")

    def handle_request(self, msg: Dict[str, Any]) -> Optional[Dict[str, Any]]:
        method = msg.get("method", "")
        req_id = msg.get("id")
        params = msg.get("params") or {}

        if req_id is None:
            return None

        try:
            if method == "initialize":
                result: Any = {
                    "protocolVersion": PROTOCOL_VERSION,
                    "capabilities": {"tools": {}, "resources": {}, "prompts": {}},
                    "serverInfo": {"name": SERVER_NAME, "version": SERVER_VERSION},
                }
            elif method == "ping":
                result = {}
            elif method == "tools/list":
                result = {"tools": TOOLS}
            elif method == "tools/call":
                name = params.get("name", "")
                arguments = params.get("arguments") or {}
                try:
                    payload = self._call_tool(name, arguments)
                    is_err = isinstance(payload, dict) and payload.get("ok") is False
                    result = {
                        "content": [{"type": "text", "text": json.dumps(payload, indent=2, ensure_ascii=False)}],
                        "isError": is_err,
                    }
                except KeyError as exc:
                    return {"jsonrpc": "2.0", "id": req_id, "error": {"code": -32602, "message": str(exc)}}
            elif method == "resources/list":
                result = {"resources": RESOURCES}
            elif method == "resources/read":
                uri = params.get("uri", "")
                mime, text = self._read_resource(uri)
                result = {"contents": [{"uri": uri, "mimeType": mime, "text": text}]}
            elif method == "prompts/list":
                result = {"prompts": PROMPTS}
            elif method == "prompts/get":
                pname = params.get("name", "")
                pargs = params.get("arguments") or {}
                if pname == "analyze_my_gpu":
                    goal = pargs.get("goal", "balanced")
                    prompt_text = (
                        f"Please call get_status, get_profile, get_recommendations, and get_memory_scan "
                        f"to analyze my GPU Curve Lab data. My goal is: {goal}. "
                        "Explain the voltage/clock trade-offs, compare the three picks against stock, "
                        "highlight any warnings or unverified cold checks, and suggest next steps."
                    )
                elif pname == "troubleshoot_instability":
                    prompt_text = (
                        "Please call get_status, get_scan_results, get_reapply_log, and get_gpu_info "
                        "to diagnose any instability, crashes, driver resets, pending crash-guard flags, "
                        "or conflicts with other GPU tuning tools. Give concrete recovery recommendations."
                    )
                elif pname == "full_tuning_wizard":
                    goal = pargs.get("goal", "balanced")
                    prompt_text = (
                        f"Guide me step-by-step through full GPU tuning (goal: {goal}) using GpuCurveLab MCP tools. "
                        "First check get_status, then help me profile, adjust settings if needed, run/continue scans, "
                        "choose and apply a proven curve, and enable startup reapply once stable."
                    )
                else:
                    return {"jsonrpc": "2.0", "id": req_id, "error": {"code": -32602, "message": f"Unknown prompt: {pname}"}}
                result = {
                    "description": f"GpuCurveLab prompt: {pname}",
                    "messages": [{"role": "user", "content": {"type": "text", "text": prompt_text}}],
                }
            else:
                return {"jsonrpc": "2.0", "id": req_id, "error": {"code": -32601, "message": f"Method not found: {method}"}}
            return {"jsonrpc": "2.0", "id": req_id, "result": result}
        except FileNotFoundError as exc:
            return {"jsonrpc": "2.0", "id": req_id, "error": {"code": -32002, "message": str(exc)}}
        except Exception as exc:
            return {"jsonrpc": "2.0", "id": req_id, "error": {"code": -32603, "message": str(exc)}}

    def serve_stdio(self) -> int:
        for line in sys.stdin:
            line = line.strip()
            if not line:
                continue
            try:
                msg = json.loads(line)
            except json.JSONDecodeError as exc:
                err_resp = {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": f"Parse error: {exc}"}}
                sys.stdout.write(json.dumps(err_resp) + "\n")
                sys.stdout.flush()
                continue
            resp = self.handle_request(msg)
            if resp is not None:
                sys.stdout.write(json.dumps(resp, ensure_ascii=False) + "\n")
                sys.stdout.flush()
        return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="GpuCurveLab MCP server (stdio)")
    parser.add_argument("--data-dir", type=Path, default=None, help="Path to GpuCurveLab data directory.")
    parser.add_argument("--exe", type=Path, default=None, help="Path to GpuCurveLab.exe (Windows).")
    args = parser.parse_args()

    data_dir = args.data_dir if args.data_dir else default_data_dir()
    exe_path = args.exe if args.exe else default_exe_path()
    server = GpuCurveLabMCPServer(data_dir=data_dir, exe_path=exe_path)
    return server.serve_stdio()


if __name__ == "__main__":
    raise SystemExit(main())
