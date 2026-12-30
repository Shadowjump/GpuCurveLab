# GPU Curve Lab: User Guide

Plain-language guide to every part of the app. For a short overview see the [README](README.md).

## 1. What undervolting is, in one minute

Your GPU follows a **curve**: for every voltage, the driver knows which clock (MHz) to run. NVIDIA's factory curve
has a safety margin, so most GPUs can run the same clock at a lower voltage. Lower voltage means less power and
heat for the same speed.

On a **gaming laptop** this matters more than on a desktop: the GPU's power limit is fixed by the laptop's firmware,
so when a game hits that limit the GPU slows down. With an undervolt each clock costs fewer watts, so inside the same
limit you get either the same speed with less heat and fan noise, or more speed.

The catch: how far a GPU can go is different for every single chip, and going too far shows up as crashes. GPU Curve
Lab finds your chip's limit by testing it, and only uses what it proved.

## 2. Before you start

- **Laptop:** plugged in, in the most powerful mode your laptop has (Performance, Turbo, Extreme…). The NVIDIA GPU
  must be the one doing the work: switch to discrete / dGPU mode if your laptop has it, or set `GpuCurveLab.exe` to
  *High performance (NVIDIA)* in Windows *Settings → System → Display → Graphics*. The app tells you if its test
  load ended up on the wrong GPU.
- **Other tuning tools back to stock:** core and memory offsets 0, no clock limit, apply-at-startup off, automatic
  tuning off (Afterburner, the NVIDIA app, M-Helper's GPU window). See the table in the README. Fans, RGB and
  overlays are fine.
- **Save your work** in other programs. A scan can freeze the PC.
- Put `GpuCurveLab.exe` in a folder where it will stay, then run it and accept the administrator prompt. On a PC that others use too,
  take `C:\Program Files\GpuCurveLab`: files in a folder made directly on a drive (like `C:\Tools`) can be changed by every account.

## 3. The window

The lab has two views, switched at the top right (it remembers your choice):

- **Simple** (the default): live clock, temperature, power and what limits the clock (**Limited by**; the temperature
  tile also shows the memory temperature when the GPU reports it), then three steps: **1 Learn your GPU**, **2 Find your
  best settings**, **3 Choose a setting** (three result cards with **Apply**, and **Manual overclock…** at the top right of that step), plus **Reset to stock** and **Reapply at
  startup / wake**. **Settings** holds the scan options, the safety margin, the point editor switch and the game overlay. Important messages (a crash that was
  cleaned up, reapply switched off) and the update offer open as small windows here.
- **Advanced**: the full lab described below: chart, profile and scan tables, the manual flat curve, power limit,
  point editor and memory overclock (beta). Its window can be resized or maximised: a wider window gives the room to
  the chart and the tiles, a taller one to the auto-tuner and its list of tested voltages. The Simple view is always
  exactly as big as its content. The lab comes back to your Advanced size when you switch views.

The lab follows the Windows display scale, up to 300 % and more. On a screen where that leaves too little room for the
Advanced view (a 4K TV at 300 %, a 1080p laptop at 150 %) it draws itself a little smaller, so that every window still
fits. It follows when you move it to a screen with another scale, for example a 4K TV; the game overlay takes the scale of the screen the game is on.

![Simple view](docs/screenshots/simple-view.png)

The rest of this section describes the **Advanced** view.

![Main window, Advanced view](docs/screenshots/main-window.png)

### Top row: live readings
**Core** clock, **Voltage**, **Temp**, **Power** (now / limit), **Load**, **Memory** clock and **Limited by**: what
holds the GPU back right now (power limit, temperature, voltage, or *not fully busy*) with the power state, e.g. P0 =
full speed, P8 = idle. *Not fully busy* in a game means the GPU waits between frames (an FPS cap, V-Sync, Reflex, or
the CPU holding the game back), so it lowers its own clock and voltage to save power, even while Load shows close to
100 %. That is normal, not the curve: the curve's clock is reached only when the game needs the whole GPU.

**Memory** adds the video memory's temperature (memory junction, the same reading HWiNFO shows) on cards that report
it: RTX 50 series and GDDR6X cards (RTX 3080 / 3090 / 40 series). It turns amber at 90 °C and red at 100 °C; the memory
scan pauses at 100 °C. The app shows no hot spot: the RTX 50 series does not report one through NVIDIA's interfaces.

**Load %** is how busy the GPU is, not how hard it works: a light load that runs in short bursts can still read 98 %.
Watts and clock are the honest numbers.

### Voltage / frequency chart
- **stock** (grey dashes): NVIDIA's factory curve for your GPU.
- **current curve** (blue): what the GPU uses now. After you apply a result it goes flat at the top.
- **live** (red dot): where the GPU is running this second.
- **stable (scan)** (green dots): the highest clock the scan proved at each voltage.
- **usual full load** (orange square): where your GPU settles at full load, from the profile.
- **heavy load** (second orange square, only when it is clearly slower): the same under the scan's own, heavier load.
- **Update card** (lower right, only when there is one; in Simple view it opens as a small window): a newer release is out. **Update and restart** downloads it,
  checks it against the release's SHA-256, replaces the exe and reopens the lab; your profile, results and curve stay.
  It waits while a profile or scan runs. **What's new** opens the release page.

### 1. Learn your GPU
**Profile my GPU** (*Profile again* in the Simple view once there is a profile) runs the app's own 3D load in a window for about 7 minutes: idle, light, medium, full, heavy. The table
shows the clock, voltage, power and temperature at each level and what held the GPU back. The **Full** row is your
*usual full load*: the scan is planned around it. Run the profile again if you change the laptop's power mode, the
power limit or the cooling (e.g. a cooling pad). Scan results are filed under the voltages planned from that usual
voltage, so after a profile that lands a few mV away the list can start empty: nothing is deleted, and the profile
before it is kept as `profile.prev.txt` in the data folder.

**Heavy** (new after 0.3.13) is the scan's error check alone. It draws more power per MHz than most games, so a GPU at its power
limit runs slower under it: an RTX 5070 Ti laptop held 2745 MHz under the lighter full load and 2512 MHz under this one, both at
stock. The full row decides which voltages are scanned and is what results are compared with. Only when no voltage holds the full
row's clock are they compared with the heavy row: *-30 MHz* then means 30 MHz slower than stock **under that load**, and light
games that ran faster at stock run at the result's clock, because an applied result is a fixed top clock. A profile from 0.3.13
or older has no heavy row. If the heavy load can't start, the profile is saved without the row and says why.

The profile measures the stock GPU. If a curve is applied it asks first and resets it: apply a curve again afterwards. A
memory overclock is only taken off while the profile runs and goes back when it ends or is stopped.

**Desktop cards: profile again after 0.3.15.** Until then the full step used a load heavier than any game: an RTX 5070 ran 2557 MHz at
935 mV under it, but 2856 MHz at 1045 mV in a real game. The new 3D scene draws about what that game draws, so the scan now covers the
voltages your games use.

**Busy** is how much of the time the GPU was working. The full step has to keep it busy. If the full step still ends with the GPU half idle (under
90 % busy, or far below its own curve, with no power or heat limit), the profile is **not saved**, because that clock
is not your real one. Then switch the laptop to discrete GPU / dGPU-only mode, plug in the charger, remove any
frame-rate cap and profile again.

### 2. Curve
- **Flat curve at [mV] → [MHz]** and **Apply**: set your own values. The app tells you whether the scan tested
  that clock at that voltage before it writes anything. Under the flat voltage every point runs the clock the scan
  proved there minus the margin, or its stock clock where nothing was tested.
- **margin [MHz]** (safety margin, default 15 = one clock step): applied clocks sit this far under what the scan's
  2-minute runs proved, at every voltage. If a game crashes on the applied curve, raise it to 30 or 45 and apply
  again. It changes the three recommendations and the next Apply; the curve already applied keeps its own margin.
- **Point editor** (off by default; shown once the scan has results, where the reapply tick box was): adds **Edit…**, a list of every point under the flat voltage with its
  stock clock, what the scan proved and what the lab curve gives it. Pick a point and pull it **down**: never above
  the lab curve, so nothing untested is added. A lowered point also caps the points under it. Use it when one
  voltage crashes in a game while the rest is fine. Lowered points stay with the curve (reboot, wake, memory scan)
  and are kept by a later Apply while the editor is on; with it off, the next Apply drops them.
- **Reset to stock**: back to NVIDIA's factory curve and memory clock, immediately. The saved curve and memory setting are
  forgotten.
- **Manual overclock…**: your own core and memory offset instead of a lab curve (see *Manual overclock* below).
- **Re-read**: reads the curve from the GPU again (e.g. after another tool changed it).
- **"Your GPU settings were changed"**: while the lab is open it checks every few seconds that the GPU still has the curve and
  memory offset the lab set. If not (another tuning tool, sleep, a driver restart), it says what is different and offers
  **Apply again** and **Reset to stock**. It never puts those back by itself: if a game or the driver crashed just before, the
  settings may be too high. It can't tell which program did it, and it can't see a clock limit another tool set.
- **"At rest the driver shows this GPU's stock curve about N MHz too low"**: some GPUs (seen on an RTX 5070 Ti laptop) report a
  lower stock curve after a rest than they run under load. Until 0.3.10 a curve applied at rest could then run about that much
  too fast, and *stock + 300* was much less than it said. The lab now keeps the stock curve as read under full load (profile,
  scan, or a game while the lab is open) and corrects the reading with it; before the first one it uses your profile. If an applied curve still runs
  more than 60 MHz off under load while the lab is open, it writes the same clock and voltage once more with the right offsets and says so. It
  never changes the clock or voltage you chose. After updating, **Continue scan** goes on from your results.
- **GPU info…**: writes a report (GPU, driver, curve, the app's files; no personal data) and opens it. Attach it
  when you report a problem.
- **Power limit** (only on cards that allow it, mostly desktops): percent of the card's default. Set it before
  profiling.
- **Memory overclock (beta)…**: opens the memory window (see *Memory overclock (beta)* below). The label next to it shows the
  memory setting now in the driver.
- **Reapply at startup / wake**: puts your curve (and memory setting and power limit) back after every reboot and sleep. When the
  scan has results this tick box sits next to the result buttons instead.

### 3. Auto-tuner
- **Start scan / Continue scan**: starts, or carries on after a stop or crash.
- **Stop**: ends the current step cleanly; progress is kept.
- **Start over**: forgets all scan results and starts from zero (the profile stays).
- **Try up to: stock + N MHz**: how far above the stock clock it may try (default 300). Higher values are allowed but
  raise the risk of a hard freeze; above 300 it climbs one clock step at a time.
- **Voltages A to B mV**: which voltages it tests. Until you change them they follow your profile: 200 mV below the
  usual full-load voltage up to it. Go lower to look for settings that use less power, or shorten the range for a
  shorter scan. An end you leave at its automatic value keeps following the profile. The lowest value allowed is where
  the curve's flat bottom ends: below that every voltage runs the same idle clock.
- **every N mV**: 25 is the normal step. 12 also tests the curve point halfway between (the *finer voltage steps* of
  earlier versions), 5 tests every point of the curve. Each voltage takes about 5–12 minutes.
- **Settings → Test options…**: the step while climbing (60 MHz, can be made smaller), how far below stock it searches
  before it gives up on a voltage (300 MHz), and the length of each test (30 s) and of the confirm run (120 s), which can
  be made longer. The last steps are always 15 MHz: that is one clock step of the GPU.

Results are kept when you change any of these. A voltage outside the new range stays in the list and still counts for the
recommendations, but the scan tests nothing more there.

The **table** has one row per tested voltage:

| State | Meaning |
| :--- | :--- |
| testing / confirming | this voltage is being worked on |
| waiting · ok so far X | started earlier, X passed so far; the scan comes back to it |
| cooling for cold check / cold check X | the GPU cools down, then X runs briefly on the cool GPU |
| outside the range · ok so far X | started with another range or step; not tested any further unless you bring it back in |
| power-limited | the clock is held back by the power limit, not by stability |
| GPU won't go under 800 mV (example) | your card's lowest voltage, even at idle: anything lower can't be tested or used |
| ran at X mV instead | at every clock tried the GPU ran at the higher voltage X, so this voltage has no result (not a failure) |
| can't reach it (power limit) | the power limit stops the GPU before any clock above stock |
| nothing stable | no clock passed at this voltage |
| not tested: can't hold clocks this low | the driver refuses a clock cap on this GPU, so clocks that low can't be tested (not a failure) |
| done | best clock found and confirmed with a 2-minute run (or the length you set) |
| same as lower voltage | a higher voltage didn't give more clock, so it uses the lower one's result |
| passed +300, may go higher | every clock up to your *Try up to* setting passed, so your setting ended the search, not the GPU. Raise it and press *Continue scan* to go on from there (also shown as *N @ M mV, may go higher* when the GPU ran it at M mV) |
| — under *Gain* | nothing above the stock clock was proven at this voltage (often the power limit). It doesn't mean stock is unstable there; a minus number is only shown when stock, or less, really failed |
| X needs Y mV, as lower · X needs Y mV | the GPU ran X, but at the higher voltage Y: it doesn't count for this voltage |
| voided: failed at a higher mV | this voltage's pass no longer counts: the same clock, or a lower one, failed at a higher voltage. More voltage never makes a clock less stable, so the failure wins. The row then shows what a lower voltage proved, or nothing; the recommendations already leave the voided pass out, so there is nothing you need to do |
| cold check due | waiting for the cold check (also shown after *same as lower*) |
| cold ✓ | passed the cold check: ran without errors on the cool GPU, at the full clock or at least as fast as in the hot confirm run |
| cold: not reached | even cool, the GPU ran slower than in the hot confirm run, so there is nothing to judge (not a failure) |

**Stable MHz** is what passed; **Gain** is how much above stock that is at the same voltage; **MHz/mV** is
efficiency.

The three **Apply** buttons under the results apply a ready-made curve (you confirm first):
- **same speed**: your stock clock (the profile's full row; its heavy row if no voltage holds that clock) at
  the lowest voltage that passed it with the safety margin to spare (15 MHz by default). Best default for laptops. Up to 0.3.11.1 the default margin didn't count here, so this pick may now be a step
  higher in voltage; the curve you already applied doesn't change by itself.
- **best efficiency**: the most MHz per mV among the proven results (the knee), close to the most clock per watt.
- **max OC** (*Most performance* in the Simple view): the highest clock that passed, minus the safety margin (15 MHz by default), at the lowest voltage that
  ran within one bin of it.

The applied one turns green and says *(active)*.

**Light and heavy games.** The clock in a result's name is its ceiling. At the end of the scan each of the three curves goes on the
GPU for half a minute, stock too, and both views then show what it really ran at: clock, voltage and power (Simple: power against
stock). *Light games* is a load that leaves power to spare, *heavy* the 3D scene at
full load, as in the profile (laptops: the scan's own error check, the profile's heavy row).
A heavy game hits the power limit first, so it runs lower than the ceiling, at stock as well; the very heaviest go lower still. An
error during this counts like any other: that voltage is searched again lower. A scan finished with 0.3.13.3 or older gets the
numbers with **Continue scan** (about 2 minutes); changing the margin asks for it again.

### Manual overclock

New in 0.3.17. **Manual overclock…** (step 3 in Simple, **2. Curve** in Advanced) sets one **core clock** offset and one **memory clock**
offset, like the two sliders of MSI Afterburner. No profile or scan is needed.

![Manual overclock window](docs/screenshots/manual-overclock.png)

- **Apply** replaces everything the lab had applied: the curve, its clock limit and the memory offset. The core offset is added at every
  voltage. The power limit stays as it is. The button is green while a manual overclock is on.
- Applying one of the lab's results later replaces the manual overclock again, its memory offset included.
- **Reapply at startup / wake** brings it back after a reboot or sleep, with the same protection as a curve: if the PC crashes within
  60 seconds of applying, it is not applied again.
- **Nothing here is tested for you.** Go up in small steps (15 MHz core, 50 MHz memory) and run the **Stress test** after each. Above +300 MHz
  core the lab asks first. Too much memory offset can also cost speed without any crash; **Compare with stock** shows it.
- Where the driver doesn't allow a memory offset, that part is greyed out.

### Memory overclock (beta)

**Beta for now:** it has been tested on few GPUs, so check your games after applying it and report problems.

Optional, after the profile. **Start memory scan** first measures the memory at stock, then raises it 200 MHz at a
time (then 50 MHz steps near the limit). Each step runs 30 s while climbing and a minute near the limit: the test
fills most of the video memory, checks every bit, and measures the real speed with a plain copy. During the scan the app pins the GPU clock a little under your
usual full-load clock and the memory at the clock under test: under a steady compute load NVIDIA drivers otherwise
drop to a slower memory state where an offset doesn't apply (some run the test a little under full speed even so; the scan
measures that at stock and makes up for it in every step), and one fixed core clock keeps the speeds comparable (a
step where the core still drops, from power or heat, shows as "not reached"). The window lists each offset with its
speed and result:

![Memory scan](docs/screenshots/memory-scan.png)

| Result | Meaning |
| :--- | :--- |
| short test passed | no wrong data for 30–60 s. Only enough to go on climbing: **not** proof that it is stable, so it can't be applied |
| confirmed | no wrong data in the long run (5 minutes by default), which also switches the memory clock down and up where possible |
| read slower, measuring again… | this clock read slower than a lower one; both are measured again before it counts |
| slower | no errors, but at least 0.5 % slower than a lower clock, three times in a row, or the speed fell more than 5 % during the long run, twice: the memory is repeating bad transfers (too high) |
| ERRORS | wrong data, or the driver stopped the test: unstable (the "artifacts before a freeze"). The reason is in the row |
| not reached | the driver or power limit kept the memory below the asked clock |

The best offset is the lowest one within 0.5 % of the top speed; it's confirmed with a 5-minute run, during which the memory clock also drops to idle and
comes back about every 20 seconds, as it does in normal use (if the driver allows it and one such switch at stock speed
passed; otherwise it runs at one clock). **Until that run has passed, nothing can be applied.**
If the speed falls more than 5 % by the last minute of that run, it doesn't count: the lab measures stock while the GPU is still
warm and runs the confirm once more. If stock is slower too, it's heat or another program, and the scan stops without a result.
**Apply +X MHz** uses one 50 MHz step under it; to use a lower one instead, click any passed row at or under the best first.
 **Memory to stock** removes it. The scan takes 10–25 minutes; your
curve runs at stock meanwhile and comes back when it ends or you stop it. Stop / crash / close: progress is kept,
**Continue memory scan** carries on (a crash counts as errors at that step). On laptops faster memory takes a little of the power
limit, so compare your FPS before and after.

**Checked** shows how often the test data was read back and how much memory it filled; click a row (or point at it) for
its duration, speed range and temperatures. After an error the lab puts the memory back to stock first and then starts the
test again, up to 6 times; if the driver doesn't recover it says why and stops: restart the PC and press Continue.

**Options…** sets the first and the highest offset tested, the steps, the safety step under the best, and the test
lengths. Steps can only be made smaller and tests longer than the defaults: a big jump can freeze the PC, a short test
misses errors. The test can't play a video or a game: if you see artifacts there, raise the safety step or choose a lower
row.

### Load test: stress, benchmark, compare with stock
A 3D scene drawn by the lab itself, about as heavy for the GPU as a demanding game. **Simple** has three buttons under the
result cards; **Advanced** has **Load test…** in the Curve card. It fills the screen; **Esc** stops it.

- **Stress test**: runs until you press Esc. The strip in the corner shows FPS, power, clock, voltage and temperature, with a
  graph of temperature and clock, and says when the temperature holds. Every 5 seconds the GPU draws one hidden picture that
  must come out the same to the last pixel. If it does not, the lights of the card stay red. **UNSTABLE** means that, or that the
  driver restarted and dropped your setting, so use a less aggressive one. For the last 6 seconds of every 40 the load switches on and off, because some curves
  only fail when the clock jumps.
- **Benchmark** (about 2 minutes): warms up until the temperature stops rising, then measures. Score = average FPS x 100.
- **Compare with stock** (about 5 minutes): measures stock and the setting you have applied, each twice, and shows FPS, power,
  clock, voltage and temperature side by side. With stock applied it asks which of the scan's results to compare. The lab
  switches by itself, and the GPU ends on what you had before, also after Esc.

Differences smaller than the repeats of the same setting differ from each other count as "same speed". Many laptops slow the
graphics memory now and then while they are at the power limit, mostly at stock; the result says so, and then varies per run. Every result is added to
`load-test.txt` in the data folder. A passed stress test is a good sign, not a proof: the scan's checked load finds errors
that no picture shows.

### Game overlay
**Settings → Overlay options…** (both views). Off until you tick **Show GPU, CPU and FPS numbers in games**. It draws outlined text
in the top left or top right corner of the game, only while the game is in front.

- **It needs the lab open.** Minimized to the tray is enough; close the lab and the overlay is gone. *Reapply at startup / wake* does
  not start it.
- **What it can show:** CPU temperature, power, usage and clock (the fastest core); GPU temperature, power, usage, used VRAM,
  clock and voltage; RAM; FPS and average FPS. Tick what you want and drag items to change their order within a row.
- **CPU temperature** (AMD Ryzen or Intel) is read through [PawnIO](https://pawnio.eu/), a free driver that lets programs read the PC's
  sensors. If it isn't installed, the overlay options show **Install PawnIO**: the lab says what it is for, then downloads the official
  installer from GitHub, checks its signature and installs it. Without PawnIO that number is left out. MSI laptops can also give their own
  reading (through M-Helper or MSI's software); the lab then uses that one.
- **FPS** is the average of the last second. Its label is what the game draws with (DX12, Vulkan…), or just *FPS* when that can't be told.
  **Average FPS** counts from the start of the game, only while it is in front; turn the overlay off and on to start again.
- **Shortcut:** tick *Show / hide with a shortcut* and click the button next to it to choose your own keys (Ctrl+Shift+Alt+G at first).
- **Nothing to see?** Set the game to borderless or windowed mode: exclusive fullscreen can cover the overlay.
- It is a normal window on top of the game and puts nothing into the game. To name the graphics API it reads which graphics
  DLLs the game has loaded; untick *Graphics API* if you only want the label *FPS*.
- **With M-Helper**, which has the same overlay, M-Helper's settings win. While its overlay is on, the lab's stays off, and comes back
  within seconds when you turn M-Helper's off or close M-Helper. If M-Helper's overlay has a shortcut, the lab uses that one instead
  of its own, also while M-Helper is closed. Change it in M-Helper.

## 4. During a scan

![The scan's load window](docs/screenshots/scan-load.jpg)

- A window with a 3D graphics card opens: that's the test load, the same scene as in the load test. **Closing it stops the scan.**
  It shares the GPU with the error check, so it can get choppy: that's a full GPU, not a fault.
- **The text in that window** says what is being tested and why, the time left, the clock, voltage, power and temperature right now,
  whether this test has found an error, and how the step before ended. When a clock fails, the line turns red and the
  lights of the 3D card glow red for about 15 seconds while the scan carries on. "The GPU does not get there" is
  not an error: a limit (often power) kept the clock lower. The profile's window shows its step and the numbers.
- **Two checks run at once.** The error check compares calculations bit for bit all the time. Every two seconds the scene also draws
  one fixed picture out of sight, and it must match the one drawn on the stock curve to the pixel. That tests the graphics parts of the
  GPU, which calculations never touch. The log then says "wrong pixels in the 3D scene".
- Fans get loud. That's expected.
- **The load adjusts itself.** At each step the 3D load is turned up as long as the GPU still runs the clock under test, and
  turned down when the power limit, the temperature or the clock says stop. So every voltage is tested about as hard as it can
  be there. Up to 0.3.11.1 the scan used a much lighter load on laptops (70 W instead of 112 W at the same voltage on an RTX
  5070 Ti laptop), so a result could pass the scan and still crash in a heavy game. **Laptop results from those versions: press
  *Start over* and scan again.** Versions 0.3.11.2 to 0.3.12.1 could keep the load too heavy for a step: every voltage then
  said *power-limited* and max OC could end up under your usual clock. In 0.3.11.1 to 0.3.12.2, one wrong result could also make
  every later step fail within a second, so the scan ended early with low clocks. If yours did either, press *Start over* too.
- **Near the power limit the load gets lighter, not the clock lower.** When even the error check alone is too much for the clock
  under test, a lighter load replaces part of it (the check never stops). Up to 0.3.13.1 the scan could not go
  under the check alone, and it kept going back to a load it had just found too heavy: a 140 W RTX 5070 Ti laptop stopped at
  2550 MHz and light games were then held under their stock clock. If most of your rows say *power-limited*, press *Start over*.
- **Every confirm run ends with 40 seconds of the heaviest load.** The GPU drops to lower clocks and voltages by itself there, as
  in a heavy game, and it must still calculate without an error on the way down.
- **Short black screen** (a few seconds): the NVIDIA driver restarted because a clock was too high. The 3D window
  turns red and says "the GPU crashed"; the lab goes back to stock, marks that clock unstable, opens a new window and goes on lower by
  itself. If the lab itself is ever ended during a scan, its helper process puts the curve back to stock.
- **Frozen PC:** hold the power button, start Windows, open the app, press **Continue scan**. The step that was
  running counts as unstable.
- **Cold check** at the end: the load stops while the GPU cools to about today's idle temperature (the coolest it
  read in the last 3 hours, so it follows the room; a hot day just stops at the coolest it gets, about 2 minutes per
  result), then each result runs for 24 seconds. Fans go quiet and loud in turns.
- When it says *Scan finished, cold check included*, pick a result.

## 5. After applying

Play your usual games for a while. If a game crashes, freezes or shows glitches (rare, the scan already leaves a
margin): press **Reset to stock**, then apply a less aggressive result (**same speed** is the safest), or set your own
values a step lower. If it keeps happening, raise the **margin** to 30 or 45 MHz and apply again; if only one voltage
is the problem, turn on the **Point editor** and lower that point.

When you're happy, tick **Reapply at startup / wake**. It creates a Windows scheduled task named
`GpuCurveLab Reapply`. It works for every Windows account on the PC, also one without administrator rights. (Up to 0.3.13 it
worked only for the account that ticked the box. Ticked it back then? Open the lab once after the update.) The task starts its own copy of the app in
`C:\Program Files\GpuCurveLab Reapply`, which only administrators can change; unticking deletes it. If the PC ever crashes within 60 seconds of a reapply, the reapply switches itself off and you
start with a stock GPU. If the app was closed by force in the middle of a scan, the next reapply first puts the curve
the scan left behind back to stock.

## 6. Questions

**Will this damage my GPU?** It doesn't raise the GPU's maximum voltage; it moves clocks to lower voltages. The usual risk is crashes during
the scan, not damage. Still: experimental software, your own risk.

**Do I need to keep the app open?** No. Apply writes into the NVIDIA driver and it stays after you close the app,
until a reboot, sleep or driver reset; **Reapply at startup / wake** brings it back after those. Minimize sends the
window to the tray (click the tray icon to bring it back).

**Can it start with Windows?** Yes: **Settings > Start with Windows, in the tray**. It opens without a window about 40 seconds after you
sign in, for the overlay and the tray readings. Opening the app again then shows that window. Your curve doesn't need this: *Reapply at
startup / wake* works without the app open. The two are separate, and both use the protected copy in `C:\Program Files\GpuCurveLab Reapply`.

**I'm going to reinstall Windows. Do I have to scan again?** No. **Settings > Export results…** saves the profile, the scan results and
your settings in one file. Copy it to another drive before you format, then use **Import results…** in the new Windows and press Apply.
The file works for the same graphics card only: every card is different, even two of the same model. What the lab had before an
import is kept in a folder `before-import-…` in `C:\ProgramData\GpuCurveLab`.

**Does it change the power limit or fans?** Fans: no. Power limit: only if you change it yourself, on cards that
allow it.

**My laptop has a MUX / Advanced Optimus.** Use discrete / dGPU mode for the scan if you can. The applied curve works
in every mode.

**Do I need to scan again after a driver update?** Usually not. If the curve is stock after an update (Advanced: the
curve card says so; Simple: no result card shows **Active**), reapply or reboot. After a big driver change, a new scan doesn't hurt.

**Different power modes on my laptop?** One curve covers them all: with fewer watts the GPU sits on a lower point of
the same tested curve. Profile in the mode you game in.

**How do I remove it completely?** Untick **Reapply at startup / wake** and **Start with Windows, in the tray** (this also deletes the tasks and their copy of the app), press **Reset to stock**, close the app,
delete `GpuCurveLab.exe` and the folder `C:\ProgramData\GpuCurveLab`. If `C:\Program Files` has a folder whose name starts with
`GpuCurveLab Reapply (not used`, delete that too: the lab found it open to other accounts and put it aside.

**It says it can't read the curve.** Your GPU or driver doesn't expose it. Nothing was changed. Send the
**GPU info…** report (Advanced view) in an issue.

**Something else went wrong.** [Open an issue](../../issues) with the **GPU info…** report (Advanced view) attached and what you did.
