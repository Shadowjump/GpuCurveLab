# GPU Curve Lab

Undervolt / overclock tool for NVIDIA GPUs on Windows. It measures how your GPU really runs, tests lower voltages
step by step under an error-checking load, and applies a flat voltage/frequency curve from what it proved stable.

**Experimental. Use at your own risk.** The scan pushes the GPU until it fails; expect driver resets (black screen
for a few seconds) and, rarely, a frozen PC that needs a hard reset. Tested so far on an RTX 5070 Ti Laptop GPU and
an RTX 5080 desktop card. Not affiliated with NVIDIA.

## Download

One file, nothing to install: get `GpuCurveLab.exe` from [Releases](../../releases/latest) and run it (it asks for
administrator rights: writing the V/F curve needs them).

- Put it in a folder where it will stay (e.g. `C:\Tools\GpuCurveLab`) **before** ticking "Reapply at startup / wake":
  the startup task points at that exact file.
- The exe is not code-signed, so Windows SmartScreen may warn the first time: *More info → Run anyway*. The release
  lists the file's SHA-256, and the source is all here (builds with the C# compiler that ships with Windows).
- Needs Windows 10/11 x64 with .NET Framework 4.x (part of Windows) and the normal NVIDIA driver.

## Using it with other GPU tools (M-Helper, Afterburner, NVIDIA app)

⚠️ **Only one tool may set the GPU clock.** If another tool writes its clock offsets after the lab applied its curve,
the lab's curve is **wiped**: the undervolt is gone and nothing tells you. So in every other tool, before you
profile and for as long as you use the lab's curve:

| In the other tool | Set it to |
| :--- | :--- |
| Core clock offset | **0** |
| Memory clock offset | **0** (the lab never touches memory) |
| Max clock / frequency limit, curve lock | **off** |
| Apply at startup (Afterburner: *Apply overclocking at system startup*; saved profiles) | **off** |
| Automatic tuning (NVIDIA app *Enable automatic tuning*, Afterburner OC Scanner curve) | **off** |

Fan curves, power modes, RGB, overlays and monitoring are fine: only clock writes conflict.

**M-Helper** (MSI laptops): v1.0.26 and newer detect the lab. While a lab curve is applied or a scan runs, M-Helper's
GPU tuning window shows an amber *GPU Curve Lab is controlling this GPU* notice and pauses its offsets, clock limit
and *Apply on startup* (your saved values are kept). Press **Reset to stock** in the lab to give the GPU back to
M-Helper. With an older M-Helper, do it by hand: GPU tuning → **Reset**, untick *Apply on startup and after mode
changes*.

To go back to the other tool: press **Reset to stock** in the lab and untick **Reapply at startup / wake**.

## What it does

1. **Learn your GPU** – runs its own 3D load (light → full, ~6 min) and records the clock, voltage, power and
   temperature your GPU settles at. Everything after is planned around these measured numbers; nothing is assumed.
2. **Auto-tuner** – for each voltage from 200 mV below your full-load voltage up to it, finds the highest clock that
   survives a CUDA load with bit-exact result checks plus a 3D load, then confirms it with a 2-minute run.
   Progress is journaled before every step, so after a crash it continues where it stopped.
   **Cold check** (end of the scan): a hot GPU runs one or two clock bins under its curve, so a hot test can pass
   at a little less than the clock it asked for (e.g. asked 2970 MHz, ran 2940). A game started on a cool GPU runs
   the full clock. So every result is run once more on a cooled-down GPU (the goal is your own idle temperature + 8 °C,
   or as cool as your PC gets) with the clock pinned at the result, light load first, then full load. It passes when
   the GPU spent at least 8 s at that clock and voltage with zero wrong results. A result that fails cold is searched
   again below it. A scan finished before the cold check existed: press Continue to run just the cold check
   (1–2 minutes per voltage).
3. **Curve** – three suggestions from what was proven (same speed / less power, best efficiency, max OC), each with its
   own Apply button, or your own values. `Reset to stock` undoes it.

"Go up to stock + N MHz" sets how far above the stock clock the scan may go. Default 300; any value is accepted and
the driver's own range caps it. Above 300 the risk of a hard freeze rises; the scan climbs one clock bin at a time
up there.

The curve you apply is not one point: your pick is its top, and below it every point uses the clock the scan proved
at that voltage (stock where nothing was scanned). So one curve fits every power mode: with fewer watts the GPU sits
on a lower tuned point. "Start N mV below the usual voltage" sets how far down the scan reaches (default and maximum 200); a
smaller number makes the scan shorter. "Ceiling: stock + N MHz" is how far above stock it may try (default 300).

"Power limit" (percent of the card's default, like the slider in other tuning tools) appears only when the card
lets its limit be changed; the range is the card's own. Most desktop cards allow it, most laptop GPUs don't (the
laptop's firmware owns the limit), and then the box is hidden. Set it before profiling: the profile and scan
depend on it. An undervolt already buys headroom under the same limit: a lower voltage per clock costs less
power, so a power-limited GPU reaches a higher clock.

"Reapply at startup / wake" creates a scheduled task (`GpuCurveLab Reapply`) that puts the curve (and a changed power limit) back at logon and
after sleep. Unticking removes the task. If the PC dies within 60 s of a reapply, the reapply switches itself off.

## First run on a GPU nobody tested

1. Open the app. The CURVE card must show "N points, … mV". If it says the curve can't be read, stop: this GPU or
   driver is not supported, and nothing was changed.
2. Press **GPU info…** and keep the file; it is what to send if anything looks wrong
   ([open an issue](../../issues) with it attached; it holds the GPU, driver and curve, no personal data).
3. **Profile my GPU** (~6 min), then **Start scan** with the default ceiling. Stay near the PC for the first one.
4. Apply a suggestion, play something for a while, then tick **Reapply at startup / wake**, reboot and check that
   the CURVE card shows the curve as edited (log: `gpu-reapply.log` in the data folder).

## Requirements and limits

- Windows 10/11 x64, an NVIDIA GPU with its normal driver, Administrator (the curve write needs it).
- Expected to work on RTX 20-series and newer, desktop or laptop. It uses undocumented NVAPI calls; if the GPU or
  driver does not expose the curve, the app says so and changes nothing.
- One NVIDIA GPU per PC. With two or more it refuses.
- Laptops: plugged in, and the test load must run on the NVIDIA GPU (discrete mode, or set the app to the NVIDIA GPU
  in Windows graphics settings).
- Other GPU tuning tools reset to stock first: see [Using it with other GPU tools](#using-it-with-other-gpu-tools-m-helper-afterburner-nvidia-app).
  A leftover memory offset or clock cap would also end up in the lab's measurements.
- Results are tied to the physical card. Swap the GPU and the old profile / scan / curve are set aside.

## Data

`%ProgramData%\GpuCurveLab`: `profile.txt`, `scan-journal.txt`, `gpu-curve.txt`, `power-limit.txt`, `settings.txt`, `gpu-id.txt`,
`gpu-reapply.log`, `gpu-info.txt`. Delete the folder to start from zero. Nothing is sent anywhere.

Other tools may read (never write): `gpu-curve.txt` with `mv` > 0 = a lab curve is applied; mutex
`Global\GpuCurveLab.Scan` is held while a scan runs.

## Build

```powershell
.\build.ps1
```

Uses the C# compiler that ships with Windows (.NET Framework 4.x); no SDK needed. Output: `GpuCurveLab.exe`.

```powershell
.\tests\run.ps1
```

Search simulator (no GPU access): thousands of simulated scans checking convergence, the ceiling, step sizes and
journal replay.

## Command line (debug)

- `--reapply` what the scheduled task runs (no window).
- `--info` writes the GPU info report (`gpu-info.txt` in the data folder) without opening the window.
- `--dryscan` whole scan path with simulated results; the curve is never written.
- `--writetest` proves the curve write path: lowers the top of the curve by 15 MHz, reads back, resets.

## License

GPL-3.0, see `LICENSE`.
