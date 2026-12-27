# GpuCurveLab MCP Server

Zero-dependency Python 3 MCP server (`stdio`, JSON-RPC 2.0, MCP protocol `2024-11-05`) that gives **Antigravity** (or any MCP client) **full parity** with GPU Curve Lab:
- Read and analyze all `%ProgramData%\GpuCurveLab` state files on any OS.
- Manage `settings.txt`, `overlay.txt`, and journals safely.
- Control live GPU hardware on Windows via `GpuCurveLab.exe --cli <cmd> --out <tmp>`.

## Windows Quick Start

1. Download `GpuCurveLab.exe` from the **Actions** artifact (`GpuCurveLab-windows-x64`) on the fork, or build locally with `.\build.ps1`.
2. Add this to Antigravity's MCP config (`%USERPROFILE%\.gemini\antigravity\mcp_config.json`):

```json
{
  "mcpServers": {
    "gpucurvelab": {
      "command": "python",
      "args": ["C:\\ruta\\a\\GpuCurveLab\\mcp\\gpucurvelab_mcp.py"],
      "env": {
        "GPUCURVELAB_EXE": "C:\\Program Files\\GpuCurveLab\\GpuCurveLab.exe"
      }
    }
  }
}
```

> Run your MCP client / Antigravity as **Administrator** if you want write operations (`apply_curve`, `apply_manual_oc`, `set_memory_offset`, `set_power_limit`, `reset_to_stock`, `set_reapply_task`, `set_tray_task`, `run_scan`, `run_memory_scan`) to succeed without UAC prompts.

## Tools

### Read & Analyze (Windows / Linux / macOS)
- `get_status`, `get_profile`, `get_scan_results`, `get_recommendations`, `get_memory_scan`, `get_gpu_info`, `get_reapply_log`, `get_load_test_results`, `compare_margins`

### Settings, Overlay & Journals (Windows / Linux / macOS)
- `get_settings`, `update_settings` (same clamping/grid validation as `src/Lab.cs` and `src/MemScan.cs`)
- `get_overlay_settings`, `update_overlay_settings`, `toggle_overlay`
- `reset_scan_journal`, `reset_memory_journal` (requires `confirm=true`, backs up first)

### Live GPU & App Control (Windows, via `GpuCurveLab.exe --cli`)
- `get_live_telemetry`, `read_gpu_curve`
- `apply_curve` (proven-check by default; supports `lowered` point-editor overrides, `margin_mhz`, `auto_reapply`, `force`)
- `apply_pick` (`same_speed` | `best_efficiency` | `max_oc`)
- `set_curve_point`, `clear_lowered_points` (Point Editor helpers)
- `apply_manual_oc`, `set_memory_offset`, `set_power_limit`, `reset_to_stock`
- `set_reapply_task`, `set_tray_task`
- `export_backup`, `import_backup`
- `run_profile`, `run_scan`, `run_memory_scan` (supports `dry_run` and `background`, writes live status file)
- `stop_scan`, `get_scan_progress`, `get_task_result`
- `run_load_test` (`benchmark` | `stress` | `compare`)
- `check_updates`, `get_pawnio_status`, `install_pawnio`
- `run_gpucurvelab` (`info`, `writetest`, `picktest`, `reapply`, `launch_gui`, `launch_tray`, `launch_dryscan`)

## Direct Headless CLI (`src/McpCli.cs`)

`GpuCurveLab.exe --cli <command> [--out result.json] [options]`

Commands: `live`, `curve-read`, `info`, `apply-curve`, `apply-manual`, `apply-memory`, `reset-stock`, `power-limit`, `reapply-task`, `tray-task`, `export`, `import`, `profile`, `scan`, `mem-scan`, `stop-scan`, `load-test`, `check-updates`, `pawnio-status`, `pawnio-install`.

## Resources & Prompts

- Resources: `gpucurvelab://status`, `gpucurvelab://profile`, `gpucurvelab://recommendations`, `gpucurvelab://settings`, `gpucurvelab://raw/gpu-info.txt`
- Prompts: `analyze_my_gpu`, `troubleshoot_instability`, `full_tuning_wizard`

## Run Tests

```bash
python3 mcp/test_mcp.py -v
```
