#!/usr/bin/env python3
"""End-to-end tests for gpucurvelab_mcp.py over stdio JSON-RPC."""

import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SERVER = HERE / "gpucurvelab_mcp.py"
SAMPLE_DATA = HERE / "sample_data"


class TestGpuCurveLabMCP(unittest.TestCase):
    def _rpc_session(self, requests, data_dir=SAMPLE_DATA):
        payload = "\n".join(json.dumps(r) for r in requests) + "\n"
        env = dict(os.environ)
        env.pop("GPUCURVELAB_EXE", None)
        env.pop("GPUCURVELAB_DATA_DIR", None)
        with tempfile.TemporaryDirectory() as fake_dir:
            # Always point --exe to a nonexistent fake path so tests NEVER execute the real
            # GpuCurveLab.exe on Windows (including install_pawnio, apply_pick, etc.).
            fake_exe = Path(fake_dir) / "FakeGpuCurveLab.exe"
            proc = subprocess.run(
                [sys.executable, str(SERVER), "--data-dir", str(data_dir), "--exe", str(fake_exe)],
                input=payload,
                capture_output=True,
                text=True,
                timeout=15,
                check=True,
                env=env,
            )
        self.assertEqual(proc.stderr, "", f"Unexpected stderr: {proc.stderr}")
        return [json.loads(line) for line in proc.stdout.splitlines() if line.strip()]

    def test_initialize_and_lists(self):
        resps = self._rpc_session([
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {"jsonrpc": "2.0", "id": 2, "method": "tools/list"},
            {"jsonrpc": "2.0", "id": 3, "method": "resources/list"},
            {"jsonrpc": "2.0", "id": 4, "method": "prompts/list"},
        ])
        self.assertEqual(len(resps), 4)  # notification produces no response
        self.assertEqual(resps[0]["result"]["serverInfo"]["name"], "gpucurvelab-mcp")
        tool_names = [t["name"] for t in resps[1]["result"]["tools"]]
        self.assertIn("get_status", tool_names)
        self.assertIn("get_recommendations", tool_names)
        self.assertIn("compare_margins", tool_names)
        self.assertIn("run_gpucurvelab", tool_names)
        self.assertGreaterEqual(len(resps[2]["result"]["resources"]), 4)
        self.assertGreaterEqual(len(resps[3]["result"]["prompts"]), 2)

    def test_recommendations_and_picks(self):
        resps = self._rpc_session([
            {
                "jsonrpc": "2.0",
                "id": 10,
                "method": "tools/call",
                "params": {"name": "get_recommendations", "arguments": {}},
            },
            {
                "jsonrpc": "2.0",
                "id": 11,
                "method": "tools/call",
                "params": {"name": "compare_margins", "arguments": {"margins_mhz": [15, 30, 45]}},
            },
        ])
        rec = json.loads(resps[0]["result"]["content"][0]["text"])
        self.assertEqual(rec["gpu_name"], "NVIDIA GeForce RTX 5070 Ti Laptop GPU")
        self.assertEqual(rec["picks"]["same_speed"]["mv"], 885)
        self.assertEqual(rec["picks"]["same_speed"]["mhz"], 2722)
        self.assertEqual(rec["picks"]["max_oc"]["mv"], 960)
        self.assertEqual(rec["picks"]["max_oc"]["mhz"], 2895)
        self.assertTrue(any("memory" == s["topic"] for s in rec["suggestions"]))
        self.assertTrue(any("reapply" == s["topic"] for s in rec["suggestions"]))

        cmp_data = json.loads(resps[1]["result"]["content"][0]["text"])
        self.assertEqual(len(cmp_data["comparisons"]), 3)
        # At 30 MHz margin, 2745 - 30 = 2715 < 2722, so same_speed moves up to 910 mV
        m30 = cmp_data["comparisons"][1]["picks"]["same_speed"]
        self.assertEqual(m30["mv"], 910)

    def test_scan_memory_info_and_resource(self):
        resps = self._rpc_session([
            {"jsonrpc": "2.0", "id": 20, "method": "tools/call", "params": {"name": "get_scan_results", "arguments": {}}},
            {"jsonrpc": "2.0", "id": 21, "method": "tools/call", "params": {"name": "get_memory_scan", "arguments": {}}},
            {"jsonrpc": "2.0", "id": 22, "method": "resources/read", "params": {"uri": "gpucurvelab://raw/gpu-info.txt"}},
            {"jsonrpc": "2.0", "id": 23, "method": "tools/call", "params": {"name": "run_gpucurvelab", "arguments": {"action": "info"}}},
        ])
        scan = json.loads(resps[0]["result"]["content"][0]["text"])
        self.assertTrue(scan["exists"])
        self.assertEqual(len(scan["crashes"]), 1)
        self.assertEqual(len(scan["game_clocks"]), 2)
        self.assertEqual(len(scan["points"]), 4)

        mem = json.loads(resps[1]["result"]["content"][0]["text"])
        self.assertEqual(mem["base_gbps"], 510.2)
        self.assertEqual(mem["confirmed_mhz"], 800)
        self.assertEqual(mem["lowest_slow_mhz"], 1200)

        raw_info = resps[2]["result"]["contents"][0]["text"]
        self.assertIn("RTX 5070 Ti Laptop GPU", raw_info)

        # On Linux this returns ok=False cleanly; on Windows it would run GpuCurveLab.exe
        run_res = json.loads(resps[3]["result"]["content"][0]["text"])
        self.assertIn("ok", run_res)

    def test_unknown_tool_and_method(self):
        resps = self._rpc_session([
            {"jsonrpc": "2.0", "id": 30, "method": "tools/call", "params": {"name": "nope", "arguments": {}}},
            {"jsonrpc": "2.0", "id": 31, "method": "nope/method"},
        ])
        self.assertEqual(resps[0]["error"]["code"], -32602)
        self.assertEqual(resps[1]["error"]["code"], -32601)

    def test_settings_overlay_and_journal_reset(self):
        with tempfile.TemporaryDirectory() as tmp:
            dst = Path(tmp) / "data"
            shutil.copytree(SAMPLE_DATA, dst)
            resps = self._rpc_session([
                {
                    "jsonrpc": "2.0",
                    "id": 40,
                    "method": "tools/call",
                    "params": {"name": "update_settings", "arguments": {"margin_mhz": 32, "step_mv": 12, "max_above_stock_mhz": None}},
                },
                {
                    "jsonrpc": "2.0",
                    "id": 41,
                    "method": "tools/call",
                    "params": {"name": "update_overlay_settings", "arguments": {"settings": {"enabled": True, "font": "Orbitron"}}},
                },
                {
                    "jsonrpc": "2.0",
                    "id": 42,
                    "method": "tools/call",
                    "params": {"name": "reset_scan_journal", "arguments": {"confirm": False}},
                },
                {
                    "jsonrpc": "2.0",
                    "id": 43,
                    "method": "tools/call",
                    "params": {"name": "reset_scan_journal", "arguments": {"confirm": True}},
                },
                {
                    "jsonrpc": "2.0",
                    "id": 44,
                    "method": "tools/call",
                    "params": {"name": "apply_curve", "arguments": {"mv": 885, "mhz": 2722}},
                },
            ], data_dir=dst)
            s_res = json.loads(resps[0]["result"]["content"][0]["text"])
            self.assertTrue(s_res["ok"])
            self.assertEqual(s_res["settings"]["margin_mhz"], 30)  # clamped to 15 MHz bin
            self.assertEqual(s_res["settings"]["step_mv"], 12)
            self.assertEqual(s_res["settings"]["max_above_stock_mhz"], 300)  # None did not overwrite

            ov_res = json.loads(resps[1]["result"]["content"][0]["text"])
            self.assertTrue(ov_res["ok"])
            self.assertEqual(ov_res["overlay"]["settings"]["font"], "Orbitron")

            no_confirm = json.loads(resps[2]["result"]["content"][0]["text"])
            self.assertFalse(no_confirm["ok"])

            did_reset = json.loads(resps[3]["result"]["content"][0]["text"])
            self.assertTrue(did_reset["ok"])
            self.assertTrue(Path(did_reset["backup"]).exists())
            self.assertFalse((dst / "scan-journal.txt").exists())

            apply_res = json.loads(resps[4]["result"]["content"][0]["text"])
            self.assertIn("ok", apply_res)

    def test_progress_stop_pick_and_point_helpers(self):
        resps = self._rpc_session([
            {"jsonrpc": "2.0", "id": 50, "method": "tools/call", "params": {"name": "get_scan_progress", "arguments": {"kind": "all"}}},
            {"jsonrpc": "2.0", "id": 51, "method": "tools/call", "params": {"name": "stop_scan", "arguments": {}}},
            {"jsonrpc": "2.0", "id": 52, "method": "tools/call", "params": {"name": "apply_pick", "arguments": {"pick": "same_speed"}}},
            {"jsonrpc": "2.0", "id": 53, "method": "tools/call", "params": {"name": "set_curve_point", "arguments": {"mv": 860, "max_mhz": 2580}}},
            {"jsonrpc": "2.0", "id": 54, "method": "tools/call", "params": {"name": "clear_lowered_points", "arguments": {}}},
        ])
        prog = json.loads(resps[0]["result"]["content"][0]["text"])
        self.assertTrue(prog["ok"])
        self.assertTrue(prog["core"]["journal_exists"])
        self.assertTrue(prog["memory"]["journal_exists"])

        stop_res = json.loads(resps[1]["result"]["content"][0]["text"])
        self.assertIn("ok", stop_res)

        pick_res = json.loads(resps[2]["result"]["content"][0]["text"])
        self.assertEqual(pick_res["pick"], "same_speed")
        self.assertEqual(pick_res["chosen"]["mv"], 885)

        pt_res = json.loads(resps[3]["result"]["content"][0]["text"])
        self.assertIn("ok", pt_res)

        clr_res = json.loads(resps[4]["result"]["content"][0]["text"])
        self.assertIn("ok", clr_res)

    def test_loadtest_updates_pawnio_and_overlay_toggle(self):
        with tempfile.TemporaryDirectory() as tmp:
            dst = Path(tmp) / "data"
            shutil.copytree(SAMPLE_DATA, dst)
            resps = self._rpc_session([
                {"jsonrpc": "2.0", "id": 60, "method": "tools/call", "params": {"name": "toggle_overlay", "arguments": {"enabled": True}}},
                {"jsonrpc": "2.0", "id": 61, "method": "tools/call", "params": {"name": "run_load_test", "arguments": {"kind": "benchmark"}}},
                {"jsonrpc": "2.0", "id": 62, "method": "tools/call", "params": {"name": "check_updates", "arguments": {}}},
                {"jsonrpc": "2.0", "id": 63, "method": "tools/call", "params": {"name": "get_pawnio_status", "arguments": {}}},
                {"jsonrpc": "2.0", "id": 64, "method": "tools/call", "params": {"name": "install_pawnio", "arguments": {}}},
                {"jsonrpc": "2.0", "id": 65, "method": "tools/call", "params": {"name": "run_gpucurvelab", "arguments": {"action": "launch_tray"}}},
            ], data_dir=dst)
            ov = json.loads(resps[0]["result"]["content"][0]["text"])
            self.assertTrue(ov["ok"])
            self.assertEqual(ov["overlay"]["settings"]["enabled"], "true")
            for idx in range(1, 6):
                payload = json.loads(resps[idx]["result"]["content"][0]["text"])
                self.assertIn("ok", payload)

    def test_untested_oc_confirmations_and_limits(self):
        resps = self._rpc_session([
            {"jsonrpc": "2.0", "id": 70, "method": "tools/call", "params": {"name": "apply_curve", "arguments": {"mv": 885, "mhz": 2900, "force": True}}},
            {"jsonrpc": "2.0", "id": 71, "method": "tools/call", "params": {"name": "apply_manual_oc", "arguments": {"core_offset_mhz": 100}}},
            {"jsonrpc": "2.0", "id": 72, "method": "tools/call", "params": {"name": "apply_manual_oc", "arguments": {"core_offset_mhz": 600, "confirm_untested": True}}},
            {"jsonrpc": "2.0", "id": 73, "method": "tools/call", "params": {"name": "apply_manual_oc", "arguments": {"core_offset_mhz": 100, "mem_offset_mhz": 3500, "confirm_untested": True}}},
            {"jsonrpc": "2.0", "id": 74, "method": "tools/call", "params": {"name": "apply_manual_oc", "arguments": {"core_offset_mhz": 100, "mem_offset_mhz": -1200, "confirm_untested": True}}},
            {"jsonrpc": "2.0", "id": 75, "method": "tools/call", "params": {"name": "apply_manual_oc", "arguments": {"core_offset_mhz": 350, "confirm_untested": True}}},
            {"jsonrpc": "2.0", "id": 76, "method": "tools/call", "params": {"name": "set_memory_offset", "arguments": {"mem_offset_mhz": 3500}}},
            {"jsonrpc": "2.0", "id": 77, "method": "tools/call", "params": {"name": "set_memory_offset", "arguments": {"mem_offset_mhz": -1500}}},
        ])
        for i in range(8):
            payload = json.loads(resps[i]["result"]["content"][0]["text"])
            self.assertFalse(payload["ok"], f"Expected rejection for request {i}: {payload}")
        self.assertIn("confirm_untested", json.loads(resps[0]["result"]["content"][0]["text"])["error"])
        self.assertIn("confirm_untested", json.loads(resps[1]["result"]["content"][0]["text"])["error"])
        self.assertIn("-500 .. +500", json.loads(resps[2]["result"]["content"][0]["text"])["error"])
        self.assertIn("-1000 .. +3000", json.loads(resps[3]["result"]["content"][0]["text"])["error"])
        self.assertIn("-1000 .. +3000", json.loads(resps[4]["result"]["content"][0]["text"])["error"])
        self.assertIn("confirm_above_300mhz", json.loads(resps[5]["result"]["content"][0]["text"])["error"])
        self.assertIn("-1000 .. +3000", json.loads(resps[6]["result"]["content"][0]["text"])["error"])
        self.assertIn("-1000 .. +3000", json.loads(resps[7]["result"]["content"][0]["text"])["error"])


if __name__ == "__main__":
    unittest.main()
