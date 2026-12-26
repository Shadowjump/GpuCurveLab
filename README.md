# GPU Curve Lab

**Automatic undervolting for NVIDIA RTX GPUs, made for gaming laptops.** It learns how your GPU really runs, tests
every voltage step by step under an error-checking load, and applies a voltage/frequency curve built only from what
it proved stable. One small exe, nothing to install, free and open source (GPL-3).

![GPU Curve Lab on an RTX 5070 Ti laptop](docs/screenshots/simple-view.png)

*An RTX 5070 Ti Laptop GPU after a scan: the same 2722 MHz at **885 mV instead of 1010 mV**, roughly 23 % less GPU
power for the same speed (the app's estimate).*

![The scan's load: a 3D graphics card with the test's live numbers](docs/screenshots/scan-load.jpg)

*The load the scan and the profile run: a 3D scene about as heavy as a demanding game, which says what is being tested, the live
numbers and whether an error was found. Screenshot of a scan on an RTX 5070 Ti laptop.*

It opens in the **Simple** view: three steps and three results to pick from. **Advanced** (top right) is the full lab:
the chart, the tables, the flat curve you type in, power limit, the point editor and memory overclock (beta).

- **Who it's for:** gaming laptops with an NVIDIA RTX GPU (MSI, ASUS, Lenovo, Dell, HP, Razer, Acer, …). On a laptop
  the GPU's power limit is set by the firmware and can't be raised, so the voltage is the one lever left: less
  voltage for the same clock means less heat, less fan noise, and more clock inside the same watts. Desktop RTX
  cards work too.
- **Which GPUs:** NVIDIA **RTX 20, 30, 40 and 50 series**, laptop and desktop. Tested so far on an RTX 5070 Ti Laptop
  GPU and on RTX 5070 and RTX 5080 desktop cards; every other model is expected to work but unconfirmed. If your driver doesn't
  let it read the curve, it says so on the first screen and changes nothing.
- **Windows 10 / 11 (64-bit)**, the normal NVIDIA driver, administrator rights (writing the curve needs them).

**Experimental. Use at your own risk.** Finding the limit means crossing it: during a scan expect short black
screens (the NVIDIA driver restarting) and, rarely, a frozen PC that needs a hard reset. The lab is built for that:
every step is saved before it runs, so it carries on where it stopped. Not affiliated with NVIDIA.

## Download

Get **`GpuCurveLab.exe`** from [Releases](../../releases/latest), put it in a folder where it will stay
(e.g. `C:\Program Files\GpuCurveLab`) and run it. That's all: one file, no installer, no other files needed.

- Windows SmartScreen may warn the first time because the exe is not code-signed: *More info → Run anyway*. The
  release lists the file's SHA-256, and all the source is here (it builds with the C# compiler that ships with
  Windows).
- **Reapply at startup / wake** and **Start with Windows, in the tray** are the two things that add a file elsewhere: their startup tasks run with
  administrator or system rights, so they start their own copy of the exe in `C:\Program Files\GpuCurveLab Reapply`, where only administrators can change it.
  The lab keeps that copy up to date when you open it, and deletes it when you untick both boxes.
  For the same reason only administrators can change the lab's data in `C:\ProgramData\GpuCurveLab`; other programs can read it.
- Updates (0.2.1+): at start the lab checks this page's latest release. When there is a newer one, a card in the
  chart (Advanced) or a small window over the lab (Simple) offers **Update and restart**: it downloads the exe, checks its SHA-256 against the release, swaps it in
  place and reopens. Nothing installs without that click, and not while a profile or scan runs. Your profile,
  results and curve are kept. Start it with `--noupdate` to skip the check.

📖 **New to this? Read the [User Guide](USER_GUIDE.md)**: every button, what the numbers mean, and what to do when
something goes wrong.

## Quick start

1. **Laptop:** plug it in, use the most powerful mode your laptop has (e.g. Performance / Extreme), and make sure
   the NVIDIA GPU is the one that draws (discrete / dGPU mode, or set `GpuCurveLab.exe` to the NVIDIA GPU in
   Windows *Settings → System → Display → Graphics*).
2. **Reset other GPU tuning tools to stock** (Afterburner, the NVIDIA app's auto-tuning, M-Helper's GPU offsets):
   see [Using it with other GPU tools](#using-it-with-other-gpu-tools).
3. Step 1, **Profile my GPU** (about 7 minutes, hands off).
4. Step 2, **Start scan** (about 1–1.5 hours on a laptop, longer if it crashes along the way). Stay near the PC the
   first time. After a black screen or freeze: reopen the app and press **Continue scan**.
5. Step 3, pick a result: **Same speed, less power**, **Best efficiency** or **Most performance** (in Advanced:
   **Apply: same speed / best efficiency / max OC**). Play for a while, then tick **Reapply at startup / wake** so it
   comes back after every reboot and sleep.

Changed your mind? **Reset to stock** puts the GPU back to factory settings at once.

## What it does

![Auto-tuner results](docs/screenshots/auto-tuner.png)

*A desktop RTX 5080: its usual 2632 MHz at 835 mV instead of 955 mV, roughly 24 % less power (the app's estimate).*

What a scan found on a desktop RTX 5070, **measured** by the lab at the end of the scan with its game-like 3D load at full power:

| Setting | Clock | GPU power |
| :--- | :--- | :--- |
| Stock | 2827 MHz | 243 W |
| Same speed, less power (2805 MHz @ 885 mV) | 2827 MHz | **163 W** (33 % less) |
| Best efficiency (2910 MHz @ 910 mV) | 2917 MHz | 179 W (26 % less) |
| Most performance (3090 MHz @ 1050 mV, scan limit raised to +500 MHz) | **3045 MHz** | 261 W (7 % more) |

One card, one scan: every chip is different, which is why the lab tests yours.

1. **Learn your GPU.** Runs its own 3D load (light → medium → full → heavy, about 7 minutes) and records the clock, voltage,
   power and temperature your GPU really settles at, and what holds it back (power limit, temperature, voltage).
   Everything after is planned around these measured numbers, not guesses.
2. **Auto-tuner.** For every voltage from 200 mV below your full-load voltage up to it (or the range you set), it raises the clock one step
   at a time and runs two checks at once: calculations (CUDA) checked bit for bit, and a 3D scene as heavy as a demanding game, whose picture must match the stock curve's to the pixel. One wrong bit or one wrong pixel is a failure,
   so it catches instability before it turns into a game crash. The load is turned up at every step until just before
   the power limit, the temperature or the clock gives way, so a voltage is proven at the current a heavy game draws there. The best clock at each voltage is then confirmed
   with a 2-minute run, plus 40 seconds in which the load climbs to its heaviest and the GPU slides down that curve as in a heavy game.
3. **Cold check.** A hot GPU runs a clock step or two under its curve, so a hot test can pass at a little less than
   it asked for (in one scan it asked for 2970 MHz and ran 2940). A game started on a cool GPU runs the full clock.
   So at the end every result runs once more on a cooled-down GPU with the clock pinned at the result. It passes only
   after 8 seconds at that voltage with zero wrong results, at that exact clock or, on a GPU that stays under its
   curve even when cool, at least as fast as the 2-minute run really was; a result that fails is searched again
   lower.
4. **Three curves to choose from**, each with its own Apply button:
   - **Same speed, less power:** the clock your GPU holds at stock under full load, at the lowest voltage that passed it with the safety
     margin to spare. The safe default.
   - **Best efficiency:** the most MHz per mV among the proven results (the knee of the curve), which in practice is
     close to the most clock per watt.
   - **Max OC** (*Most performance* in the Simple view): the highest clock that passed, minus the safety margin (15 MHz by default), at the lowest voltage
     that ran within one bin of it.

   The **safety margin** (default 15 MHz) is how far every applied clock sits under what the scan proved; raise it
   if games crash on an applied curve. The optional **Point editor** lets you pull single points of the applied curve
   down by hand, never above what the scan proved.
5. **Memory overclock** (optional, its own window; **beta for now**). Raises the video-memory clock step by step while a test fills
   most of the video memory and checks every bit, and measures the memory's real bandwidth. Wrong data = unstable;
   on GDDR6X / GDDR7 a too-high clock also shows up as *lower* bandwidth (the memory repeats bad transfers), so it
   recommends where the speed stops rising, not the highest clock that doesn't crash. Only an offset confirmed with a
   5-minute run, which also switches the memory clock down and up where the driver allows it, can be applied; Apply uses one 50 MHz step under it.

6. **Manual overclock** (optional, new in 0.3.17): your own core and memory offset, like MSI Afterburner's two sliders, without a scan. It replaces
   whatever the lab had applied, and it is not tested for you: run the built-in stress test after each step.

**Voltage range and step**: *Voltages 755 to 955 mV, every 25 mV* sets which voltages the auto-tuner tests. Until you
change it, it follows your GPU (200 mV under its full-load voltage up to it). Step 12 also tests the voltages between, 5
tests every point of the curve; each voltage takes about 5–12 minutes. Clock steps and test lengths are under
**Settings → Test options…**, the memory scan's under **Options…** in its window. Results already found are always kept.

![Curve and profile](docs/screenshots/curve-and-profile.png)

The applied curve is not a single point. Your pick is its top, and below it every point uses the clock the scan
proved at that voltage (stock where nothing was scanned). So one curve fits every power mode: with fewer watts the
GPU simply sits on a lower, also-tested point.

**The app doesn't need to stay open.** Apply writes the curve into the NVIDIA driver; it stays there after you close
the app, until a reboot, sleep or driver reset. **Reapply at startup / wake** puts it back after those (a Windows
scheduled task, no window), whichever Windows account signs in. Minimizing sends the window to the tray, e.g. to keep an eye on a long scan.

**Start with Windows, in the tray** (Settings, off at first): opens the lab without a window when you sign in, for the overlay and the tray readings.
Your curve doesn't need it.

**Reinstalling Windows?** **Settings → Export results…** saves the profile, the scan results and your settings in one file, and **Import results…**
brings them back, so there is no need to scan again. For the same graphics card only.

**Crash safety.** When a clock is too high, the NVIDIA driver restarts. The lab survives that: it puts the curve back to stock, marks that clock
as unstable, opens the 3D window again with red lights and the reason, and goes on lower by itself.

![After a GPU crash: red lights, the reason, and the scan goes on lower](docs/screenshots/scan-crash.jpg)

*Screenshot of a scan on an RTX 5070 desktop card, seconds after the GPU crashed at 3090 MHz.*

Each step is also written to disk before it runs. If the whole PC crashes during a step, that clock counts as
unstable when you reopen the app. **Reapply at startup / wake** switches itself off if the PC dies within 60 seconds
of a reapply, so a bad curve can't trap you in a crash loop.

**Load test**: a 3D scene drawn by the lab, about as heavy as a demanding game. *Stress test* runs until Esc and checks every
5 seconds that the GPU still draws the same picture to the last pixel; *Benchmark* gives a score; *Compare with stock* measures
stock and your setting one after the other and puts yours back.

**Game overlay** (optional, off at first; **Settings → Overlay options…**). Shows CPU and GPU temperature, power and load, GPU clock and
voltage, VRAM and FPS inside the game, so you can see what an applied curve really runs at. It works while the lab is open, also from the tray.

## Using it with other GPU tools

⚠️ **Only one tool may set the GPU clock.** If another tool writes its clock offsets after the lab applied its curve,
the lab's curve is **wiped** and the undervolt is gone. While it is open (also in the tray), the lab notices this within
about 20 seconds (up to a minute with reapply on) and offers **Apply again**; while it is closed, nothing tells you. In every other tool, before you profile
and for as long as you use the lab's curve:

| In the other tool | Set it to |
| :--- | :--- |
| Core clock offset | **0** |
| Memory clock offset | **0** (the lab's scans run the memory at stock, and its own Memory overclock (beta) sets the offset) |
| Max clock / frequency limit, curve lock | **off** |
| Apply at startup (Afterburner: *Apply overclocking at system startup*; saved profiles) | **off** |
| Automatic tuning (NVIDIA app *Enable automatic tuning*, Afterburner OC Scanner curve) | **off** |

Fan curves, performance modes, RGB, overlays and monitoring tools are fine: only clock writes conflict.

**[M-Helper](https://github.com/Shadowjump/M-Helper)** (MSI laptops) v1.0.26 and newer detect the lab on their own.
While a lab curve is applied or a scan runs, M-Helper's GPU window shows an amber notice and pauses its offsets,
clock limit and *Apply on startup* (your saved values are kept). Press **Reset to stock** in the lab to hand the GPU
back to M-Helper. With an older M-Helper: GPU window → **Reset**, and untick *Apply on startup and after mode
changes*.

![M-Helper steps aside while the lab controls the GPU](docs/screenshots/m-helper-steps-aside.png)

To go back to another tool: **Reset to stock** in the lab, then untick **Reapply at startup / wake**.

## Requirements and limits

- Windows 10 / 11 x64 with .NET Framework 4.x (part of Windows), the normal NVIDIA driver, administrator rights.
- NVIDIA RTX 20 series or newer. It uses the same undocumented NVAPI curve calls as other curve editors; if the
  GPU or driver doesn't expose the curve, it says so and changes nothing.
- One NVIDIA GPU per PC. With two or more it refuses.
- Laptops: plugged in, NVIDIA GPU in use (see Quick start).
- Results belong to the physical card. Swap the GPU and the old profile, scan and curve are set aside.
- The power estimate ("roughly N % less power") is calculated from voltage and clock, not measured at the wall.

## Data and privacy

Everything lives in `%ProgramData%\GpuCurveLab`: `profile.txt`, `scan-journal.txt`, `mem-journal.txt`, `gpu-curve.txt`,
`power-limit.txt`, `settings.txt`, `view.txt`, `gpu-id.txt`, `gpu-reapply.log`, `gpu-info.txt`,
`profile.prev.txt` (the profile before the last one), `reapply-seen.txt`,
`gpu-live.txt` (what the lab last set on the GPU, to notice changes from outside), `overlay.txt` (the game overlay's settings),
`load-test.txt` (results of the load test), `before-import-…` folders (what the lab had before an import).
Nothing about you or your GPU is sent anywhere. The lab goes online for two things only. The update check: at start the lab asks
GitHub for this repo's latest release (and downloads it only when you click **Update and restart**); start it with
`--noupdate` to skip the check. And **Install PawnIO** in the overlay options, when you click it.
Delete the folder to start from zero.

Other tools may read (never write): `gpu-curve.txt` with `mv` > 0 means a lab curve is applied; the mutex
`Global\GpuCurveLab.Scan` is held while a scan or a load test runs.

## Reporting a problem

Press **GPU info…** in the app (Advanced view) and [open an issue](../../issues) with that file attached. It holds the GPU, driver
and curve, no personal data. Say what you pressed and what happened.

## Build from source

```powershell
.\build.ps1
```

Uses the C# compiler that ships with Windows (.NET Framework 4.x); no SDK needed. Output: `GpuCurveLab.exe`.

```powershell
.\tests\run.ps1
```

Search simulator (no GPU access): thousands of simulated scans checking convergence, the ceiling, step sizes, the
cold check and crash recovery from the journal. Also checks *Reapply at startup / wake* and the overlay's settings and rows.

```powershell
.\tests\ui-shots.ps1 -Out C:\Temp\shots
```

Pictures of every window at several screen scales, and a check that each one fits the screen (needs an NVIDIA GPU; reads it,
changes nothing). `--uiscale 200 --uiscreen 2560x1344` makes the lab itself act as if on such a screen.

Command line (debug): `--reapply` (what the startup task runs, no window), `--info` (writes the GPU info report),
`--openoptions` (saves pictures of both options windows), `--dryscan` (whole scan with simulated results, the curve is never written), `--writetest` (proves the curve write
path: lowers the top by 15 MHz, reads back, resets).

## License

GPL-3.0, see `LICENSE`.

The overlay fonts in the exe are unmodified and under the SIL Open Font License 1.1: **Orbitron**, Copyright 2018 The Orbitron
Project Authors (https://github.com/theleagueof/orbitron), Reserved Font Name "Orbitron" ([license](fonts/OFL-orbitron.txt)), and
**Tomorrow**, Copyright 2019 The Tomorrow Project Authors (https://github.com/MonicaRizzolli/Tomorrow) ([license](fonts/OFL-tomorrow.txt)).

The overlay reads the CPU's sensor through two modules of [PawnIO](https://pawnio.eu/) by namazso, unmodified in the exe:
`RyzenSMU.bin` and `IntelMSR.bin` from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) (source there), LGPL-2.1-or-later
([license](pawnio/LGPL-2.1.txt)). The PawnIO driver itself is not included; **Install PawnIO** in the overlay options downloads its official installer.
