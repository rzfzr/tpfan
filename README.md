# tpfan

Hybrid fan control for the **ThinkPad E14 Gen 5 (AMD, Ryzen 5 7530U)** on Windows, as a service.
It keeps the BIOS fan curve for normal use and adds faster speeds above it that the BIOS never uses.

Written to replace TPFanControl, whose custom curves can't be made smooth on this machine.

## Why

Measured on BIOS R2CET49W (1.31) by writing EC register `0x2F` and reading the fan RPM (`0x84/0x85`):

| `0x2F` | Fan |
|---|---|
| `0` | off |
| `1` | 2200 rpm |
| `2` | 2500 rpm |
| `3` … `7` | **4200 rpm** (all identical) |
| `0x40` | 6300 rpm (full, "disengaged") |
| `0x80` | BIOS auto: finer internal steps (~2100 / 3300 / 3600 / 3800 rpm) but never above ~3800 |

So any manual curve jumps 2500 → 4200 rpm, and the in-between speeds exist only inside BIOS auto. No EC
register below `0x100` exposes the auto targets, so they can't be set directly.

## How it controls

- **Normal range:** fan stays in BIOS auto (smooth, fine steps).
- **Above it:** when the 6-second average of Tctl reaches 85 °C, the fan goes to 4200 rpm (level 7). It returns
  to BIOS auto after 25 s below 78 °C.
- **More steps per mode:** a mode's `FanSteps` sit above that and behave like any other step. Maximum has one:
  5300 rpm (a [held PWM duty](#in-between-speeds-duty)) from 95 °C, back to 4200 after 25 s below 88 °C.
- **Emergency:** raw Tctl ≥ 95 °C for 5 s jumps to the top step.
- **Long-load boost:** full speed (6300 rpm) only in a mode with `FanBoost` (Maximum), and only while the CPU stays
  at its limit; see [Long-load boost](#long-load-boost-fanboost). Otherwise it is never used: it's far above anything
  the BIOS does.
- **Fail-safe:** service stop or shutdown and an implausible Tctl put the fan back in BIOS auto; display off
  and suspend do too (see below). A crash exits non-zero and the service restarts.

Tctl is read directly from the CPU (SMN `0x59800`), not the EC's slower copy. EC access goes through
[PawnIO](https://pawnio.eu) with the signed modules in [src/modules](src/modules), and shares the
`Global\Access_EC` mutex with HWiNFO and LibreHardwareMonitor.

### EC safety

Windows reads EC RAM through memory here (`ECOR` is SystemMemory `0xFE00DA00`), but it still uses ports
`0x62/0x66` for EC events: on an SCI it sends query `0x84` and reads the event number. Nothing in user mode can
lock against that, so a tpfan transaction can interleave with it. The first version wrote `0x2F` back whenever
one read disagreed, and drained "stale" output bytes; at wake-up the EC raises many events, so tpfan read
event numbers (`0x24`, `0x3F`, `0x87`, `0x96`: all real `_Qxx` handlers) as fan values and rewrote the register
in bursts. Windows lost or misread those events, and on 2026-11-20..23 the TrackPoint stopped working after
wake-ups (data reporting left disabled; restarting `EPDCtrl.exe` re-enables it). Now:

- it writes `0x2F` only on a step change; `0x2F` and RPM are read every `VerifySec` (5 s), not every poll;
- a read is done twice and must agree, an output byte it didn't ask for is never taken, errors back off 5 s;
- about once a minute the EC accepts a read and never answers it (measured 2026-11-26). That is not a collision:
  with tpfan stopped, `tpfan ec-sniff` saw no other port traffic in 90 s apart from one 1.35 ms Windows event
  query, and each such failure ended with tpfan's own address byte as the last write. The firmware drops the read,
  likely while busy with internal work, so a dropped read is retried once after 5 ms. Every 10 minutes the log
  counts them (`EC last 10 min: n reads dropped by the EC and retried`)
  instead of retrying;
- a different `0x2F` is corrected only when the same value is seen on 3 checks in a row, at most once a minute;
- display off / suspend hands the fan to BIOS auto and stops EC access; display on / resume (and any >5 s
  gap in the loop) waits `QuietSec` (30 s) before touching the EC again.

If the CPU still sits at its limit under load, check the CPU tuning, not the fan. For example, Universal x86
Tuning Utility's `--tctl-temp=97` tells the CPU to boost until 97 °C, so extra cooling only becomes extra
boost.

## Install

Needs the PawnIO driver (installed by FanControl / LibreHardwareMonitor, or from pawnio.eu) and the .NET 9 SDK
to build (it runs on any newer runtime). From an elevated PowerShell in the repo:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

It builds into `publish\`, installs to `C:\Program Files\tpfan` as the auto-start service `tpfan` (depends on
PawnIO, restarts on failure) and copies the repo's `config.json` to `C:\ProgramData\tpfan\config.json`. Close other
fan tools first (it stops TPFanControl if running). To update, run it again: it always rebuilds, and the repo's
config replaces the live one (checked with `tpfan check` first, the old one kept as `config.json.bak` if it
differs), except for the live `"Mode"`, which stays. Change the config in the repo, not only in `C:\ProgramData`,
or the next install undoes it.

Remove with `C:\Program Files\tpfan\uninstall.ps1` (elevated): the service goes away and the fan returns to
BIOS auto.

## Use

| | |
|---|---|
| `"C:\Program Files\tpfan\tpfan.exe" status` | current Tctl, average, step and RPM (no admin needed) |
| `C:\ProgramData\tpfan\tpfan.log` | every step change, config reload and EC error |
| `C:\ProgramData\tpfan\config.json` | the curve; editable without admin, reloaded on save, bad edits are logged and ignored |
| `tpfan check [config]` | validate a config |

Elevated, with the service stopped (`Stop-Service tpfan`):

| | |
|---|---|
| `tpfan run [config]` | run the controller in the console (Ctrl+C hands the fan back to the BIOS) |
| `tpfan monitor [s]` | print Tctl, EC temps, `0x2F` and RPM every second |
| `tpfan dump` | hex dump of EC RAM `0x00–0xFF` |
| `tpfan set <hex\|auto>` | write `0x2F` directly |
| `tpfan probe [log]` | measure RPM for every level, then BIOS auto under full CPU load (~8 min) |
| `tpfan sweep [hex,hex-hex,...] [s]` | hold each `0x2F` value for s seconds (default 12) and print the RPM it settles at |
| `tpfan dither <low> <high> <ms> [% high] [s]` | alternate `0x2F` between two values and print the RPM every 250 ms |
| `tpfan ec-sniff [s]` | watch the EC status register and list everyone else's transactions (default 60 s) |
| `tpfan sio` | which Super I/O chip answers at 0x2E / 0x4E (here an ITE IT8227 EC at 0x4E) |
| `tpfan i2ec <hex addr> [hex count] [file]` | read the ITE EC's own address space through I2EC (read only; e.g. `1800 40` = PWM block) |
| `tpfan duty-test <hex duty> [s]` | at level 7, write the fan PWM duty (`0x1804`) once and watch it: the firmware steps it back to its rpm target within ~3 s (0x9E: 5100 rpm, back to 4200) |
| `tpfan duty-hold <hex,hex,...> [s] [ms]` | hold each duty by rewriting it every 100 ms against the firmware: 0x88 = 4817, 0x9E = 5320, 0xB4 = 5775 rpm, ±15 rpm |
| `tpfan etw-dump <provider guid> [s] [hex keywords]` | every event an ETW provider sends: count, payload size, first payload in hex, header process ids |
| `tpfan io-test [s]` | the per-process network/disk counting alone, in its own session: events handled and its CPU time |

`status.txt` is rewritten every second. Tctl comes from the CPU, so it is reported even while EC access is
paused (display off, after wake, after an EC error); only the fan part then says `paused (...)`.

`io.txt` is the per-process network and disk traffic of the last second, for tpfan-bar's tooltips: Windows has no
per-process counters for either, so the service (SYSTEM) runs an ETW session, `tpfan-io`, with
Microsoft-Windows-Kernel-Network (TCP/UDP send and receive, IPv4 and IPv6; the payload's process id) and
Microsoft-Windows-Kernel-Disk (read and write; the header's process id, so writes from the file cache count as System,
as in Task Manager). ETW filters the events by id, so the ~10× as many "copied on behalf of" network events never
arrive. Lines: `n <pid> <send B/s> <receive B/s> <name>` and `d <pid> <read B/s> <write B/s> <name>`, top 12 each.
No traffic, no events, no work.

## CPU modes

tpfan also applies CPU modes (replacing Universal x86 Tuning Utility on this laptop): `Modes` in the config, each
with power and temperature limits for the CPU's power-management firmware (SMU), the Windows power mode, the
plugged-in frequency cap and the fan's top-step thresholds. `"Mode"` picks one; tpfan-bar's mode letter
cycles it, and so does editing the config. The values for this laptop (Eco, Performance, Maximum) and how they
were measured are in the dotfiles repo, `workspaces/e14g5/cpu-tuning/README.md`.

- The SMU limits go through PawnIO's signed **RyzenSMU** module (from UXTU's install; see `src/modules`). They
  are MP1 mailbox messages (`0x3B10528` / `0x3B10564` / `0x3B10998`, ids from RyzenAdj for Cezanne: STAPM 0x14,
  fast 0x15, slow 0x16, slow time 0x17, STAPM time 0x18, Tctl 0x19, TDC/EDC 0x1A–0x1D, max performance 0x11,
  power saving 0x12). The module's own `send_smu_command` uses the other (PSMU) mailbox on this CPU, so tpfan
  writes the MP1 registers itself with `read/write_smu_register`, under the `Global\Access_PCI` mutex.
- They are sent at start, on a mode change, 2–3 s after wake, display-on and cable changes, and every
  `ReapplySec` (30 s): the firmware and Lenovo's thermal service reset them. That takes 13–27 ms.
- The Windows power mode (overlay), the active plan's `PROCFREQMAX` and its on-battery Energy Saver level
  (`EnergySaverAt`, `ESBATTTHRESHOLD`) are set only on a mode change. Energy Saver's on-battery policy here is
  Aggressive: at 30 % it halved the clock (1.9 GHz in Performance and Maximum, whatever the SMU limits) and dimmed
  the screen, so Performance and Maximum set 0 (never) and Eco keeps Windows' 30 %. Lowering the level below the
  charge also ends an Energy Saver that Windows turned on by itself; one turned on by hand stays on.
- `status.txt` ends with ` mode=<name>` (and ` smu=error` if a message was refused; the log says which).

Only for Cezanne / Barcelo (Ryzen 5000U / 7030U): other CPUs use other mailboxes and message ids. With no
`Modes` in the config tpfan never talks to the SMU.

| Elevated, service running or not | |
|---|---|
| `tpfan smu` | limits in force, from the PM table (version 0x400005 offsets) |
| `tpfan smu-raw` | the PM table's limit section, raw, for comparing two tools |
| `tpfan smu-set <hex id> <value>` | send one MP1 message, then print the limits |

### Stuck at 2.0 GHz: boost disabled in the CPU (open, 2026-12-16)

On 2026-12-16 the CPU stayed at exactly 2.0 GHz (its base clock, P0) and 5–15 W under full load, in Maximum and
Performance, plugged in. It was real: the `Actual Frequency` counter, package power and a timed instruction loop
all agreed, so this was not Task Manager's 2.00 GHz display bug.

**Cause found:** bit 25 of HWCR (MSR `C0010015`), **CpbDis** (core performance boost disable), was set on every
logical CPU: HWCR `0x18B000111` (stuck) against `0x189000111` (normal). P0 is 2.0 GHz, so with boost off the clock
can't go above it, whatever the SMU limits. These were ruled out while it was stuck:

- SMU limits: the PM table showed none binding. Package ~10 W of 35–48 W, 62 °C of 99, currents far below
  their limits. Every per-limit frequency ceiling (STAPM, PPT, TDC, thermal, HTFMAX, PROCHOT) read 4.55 GHz,
  and the PROCHOT flag was 0. Per core, CORE_CPPC_MAX was 3.3–3.85 GHz and CORE_CPPC_MIN was 2.0, and every core
  sat on the minimum (offsets: ryzen_monitor's `pm_table_0x400005`).
- Windows: no performance-limit flags, PROCFREQMAX 0, boost mode Aggressive. Switching the overlay to Balanced
  and back, or setting the boost mode to Disabled and back to Aggressive, didn't clear the bit.
- Charger: Lenovo's log (`Lenovo-Power-BaseModule/Operational`, event 105) shows the same 90 W USB-C charger
  at 12:34, when the CPU ran at 99 °C, as at 14:09, when it was stuck. The Vantage DLL reports it as 65 W.
  Unplugging and replugging didn't help.

**Fix: hibernate and resume** (a reboot should work too). The firmware re-initialises the cores and the bit came
back 0. Modern standby doesn't clear it: four sleeps on battery happened while it was presumably stuck.

**Trigger: not found.** It happened sometime between 12:35 (working, plugged in, Maximum) and 14:09 (stuck). In
between: unplugged at 12:59, Eco from 13:07 on battery, four modern-standby sleeps (13:10, 13:19, 13:31, 13:38),
plugged in at 14:08 (the ACPI EC timed out at 14:09), then Maximum. Tested afterwards with the bit clear, and none
of these set it:

- SMU power saving (`smu-set 12 0`, Eco's `Boost`), accepted (0x01), then max performance (`smu-set 11 0`).
- PROCFREQMAX 1900 plugged in, below P0: the clock went to 2.0 GHz through the P-state request (P1), with
  CpbDis still 0; removing the cap restored boost.
- Unplugged, Eco twice for about a minute (clock 1.88 GHz from best-efficiency's 1900 MHz battery cap),
  back to Performance, plugged in.

Not tested yet: sleep on battery in Eco (lid closed for a minute or two, then Performance), and firmware
events around the EC timeouts. The ACPI EC timeout (System log, ACPI event 13) shows up at most plug changes and
resumes, with no harm so far.

**Tools for next time** (outside this repo, in `%LOCALAPPDATA%\cpb-watch\`):

- `tpbin\tpfan.exe` is a build of `src` with two extra commands. `msr <hex>...` reads MSRs on every logical CPU
  through PawnIO's AMDFamily17 module: HWCR and the P-state MSRs (`C0010063`, `C0010064`, `C0010293`) are
  allowed, the CPPC MSRs (`C00102B0`–`B3`) and `C0010061` are refused (0x80070005), and the module has no write.
  `smu-raw` dumps the whole PM table. Neither command is in the repo.
- `watch.ps1` (run elevated) logs CpbDis, HWCR, P-state, clock, package power, AC and tpfan's mode every 5 s to
  `cpb.log`, and marks each change of CpbDis. It was left running on 2026-12-16.

A permanent detector would fit in tpfan. It already opens AMDFamily17 for Tctl, so it could read HWCR at each
reapply, log when CpbDis changes and add something like ` boost=off` to `status.txt` for the bar.

## Taskbar readout (tpfan-bar)

[`bar/`](bar) draws one strip on the taskbar, just left of the tray, replacing HWiNFO's tray icons and XMeters.
Left to right:

| Item | Shows | Source |
|---|---|---|
| NordVPN | an Italian and a Brazilian flag (only if NordVPN is installed). The country NordVPN is connected to is lit, the other dim; both lit when connected to any other country, both dim when disconnected. A clicked flag blinks until its connection or disconnection is done (without a click, the flag of the country the app is connecting to blinks, both for another country). **Click a flag: the fastest server in that country; click the only lit one: disconnect.** The tooltip names the server | the tunnel: a NordVPN adapter that is up (`GetIfTable2`, as for the network item); the server: the NordVPN app's log (`%LOCALAPPDATA%\NordVPN\logs\app-*.log`, its `VpnConnectionState change: Connected - Italy #454 (it454.nordvpn.com)` lines, tailed); a click runs `NordVPN.exe -c -g "Italy"` (or `-d`) |
| Mode switch | one letter per mode in the config: **E P M**. The applied one is lit (Eco green, Performance white, Maximum red), the others dim; grey while a switch is pending. **Click a letter: that mode** | `mode=` in tpfan's `status.txt`; a click rewrites `"Mode"` in its config |
| CPU | one green bar per physical core: the busier of its two threads | `\Processor Information(*)\% Processor Utility`, Task Manager's CPU figure |
| Disk | orange pie: active time | `\PhysicalDisk(_Total)\% Idle Time` (active = 100 − idle, as in Task Manager) |
| Network | ▲ send (blue, top left) and ▼ receive (green, bottom right, on a diagonal) in Task Manager's units: whole Kbps, Mbps and Gbps with one decimal below 100, written Kb, Mb and Gb on the bar (the tooltip has the full unit) | `GetIfTable2`, hardware adapters only, so VPN tunnels aren't counted twice |
| RAM | blue pie: memory in use | `GlobalMemoryStatusEx` |
| CPU power, W | blue. Its tooltip adds the clock: all threads averaged and the fastest thread, in GHz | Windows' RAPL performance counter `\Energy Meter(RAPL_Package0_PKG)\Power`; the clock from `\Processor Information(*)\Actual Frequency` (Task Manager's Speed has been stuck at the 2.00 GHz base clock since KB5132057) |
| CPU temperature and fan | Tctl in ° (white, yellow from 85, red from 95), then the fan in rpm (white on the BIOS curve, yellow while tpfan holds a step above it, red while the long-load boost is on, grey when the reading is over 15 s old, i.e. tpfan has paused longer than its 5 s back-off after an EC error (display on, wake)). One tooltip. **Click: tpfan log** | tpfan's `status.txt`: `tctl=`, `rpm=` (read every 5 s) and `step=`; `--` when tpfan isn't running |
| Battery | the charge in % (white, amber at 30 % and red at 15 % on battery), then, while charging or discharging, the time to full or empty in `h:mm` (without it the item narrows to the charge alone; the charge's colour; grey `-:--` until there is a rate; while the charge limit is on, "full" is its stop level). The time uses the rate averaged over ~30 s (the battery reports a new rate only every few seconds, and Windows' own estimate, remaining ÷ that rate, swings by hours with one busy moment). One tooltip: charge, exact watts, time to full or empty, and while plugged in the charger's rating ("Charger 90 W") | `GetSystemPowerStatus`, `CallNtPowerInformation(SystemBatteryState)`; the charger's rating from the Lenovo PM Service (below) |
| Charge limit | a small upright battery. Its colour is the battery rate (the watts): discharging yellow, orange at 18 W, red from 35 W; charging green to cyan at 45 W; white when plugged in and not charging. Its shape is the limit: dim fill to the top = no limit (charges to 100 %); filled up to a bar sticking out on both sides = limit on; empty while reading or setting, or when it can't (the tooltip says why, after the exact watts). **Click: off ↔ 88–94 %** (charge when below 88 %, stop at 94 %) | the Lenovo PM Service, see below |

The charge limit is the ThinkPad charge threshold that Lenovo Vantage sets, set the same way: Vantage asks the **Lenovo PM
Service** (`IBMPMSVC`, from the ThinkPad power-management driver, not from Vantage) over RPC through Lenovo's
`PowerRpcClient.dll`, and the service hands it to the EC, which keeps it across reboots. tpfan-bar loads that DLL
(`ClientInitialize`, then `ClientGetChargeThreshold` / `ClientSetChargeThreshold(slot 1, start, stop)`, cdecl, 1-byte
bools; signatures from Vantage's .NET wrapper `Lenovo.Vantage.PowerRpcClient.dll`). Off is `(0, 0)`, as Vantage's own
UI does it: the EC keeps the last values but reports the threshold disabled; `(0, 100)` would not do, as a start of 0
keeps the old start. The calls run on a pool thread, and the value is re-read once a minute in case Vantage changed it.
The same DLL gives the charger's rating for the battery tooltip: `ClientGetAcAdapterWattage(slot 1, int* watts, bool*
capable)` (90 with this laptop's 90 W charger; slot 0 answers not capable). It is read with the threshold, and again
1 s and 5 s after Windows sees the charger plugged in or out. The EC may keep the last charger's value after
unplugging, so the tooltip shows it only while on AC.
`bar\install.ps1` copies the DLL from Vantage's add-ins (`%ProgramData%\Lenovo\Vantage\Addins\*\*\x64\`, it isn't in the
repo); without that copy the bar looks for it there. It works from an unsigned process and without admin.

Hover an item for the exact values (per-core loads, disk read/write speed, adapter names, memory and commit in GB,
fan speed and step, long-load boost progress, time to full or empty). The CPU, disk, RAM and network tooltips also list
the top 6 processes (CPU %, disk read / write, private memory, network send / receive), grouped by name as Task Manager
groups an app ("Code (14)") and always 6 lines long so the tooltip doesn't change height. CPU and RAM come from one
`NtQuerySystemInformation` process snapshot (about 8 ms of CPU for ~390 processes), taken only while the mouse is
over one of those items: on entry, 0.5 s later (CPU shares need an interval) and then every second. Disk and network
come from tpfan's `io.txt`. Click a meter for Task Manager, the temperature and fan for the tpfan log; right-click for Task Manager, the
tpfan log, Exit. Everything is drawn in pixel fonts (7×14 digits, 5×11 for the network, 5×7 units), scaled by a whole number on larger
taskbars, so it stays sharp.

How it sits on the taskbar:

- It is a layered (per-pixel alpha) **child window of `Shell_TrayWnd`**, so it hides with the taskbar (full-screen
  apps, auto-hide) and never floats over other windows. It is a separate process: if it stops, the taskbar is
  unaffected (unlike XMeters' deskband, which runs inside Explorer).
- On the classic taskbar (StartAllBack, as here) it narrows the task buttons (`MSTaskSwWClass`) by its own width,
  so nothing is underneath it; Exit gives the width back. When the strip narrows it gives back what it took, and
  a new bar also widens task buttons left narrower by a killed one (up to the next band or the rebar's end), so no
  gap opens between them; `install.ps1` closes the running bar (not a kill) so it restores them first. Every 250 ms it checks its place and the task buttons'
  width, so after a tray change it may be misplaced for up to a quarter second.
- A hidden top-level window recreates it when Explorer restarts (`TaskbarCreated`). Errors go to
  `%TEMP%\tpfan-bar.log`.
- Not supported: vertical taskbars, the stock Windows 11 taskbar (no `TrayNotifyWnd` to sit next to) and
  secondary monitors' taskbars.

Cost, measured on 2026-11-26: 0.47 % of one core and 17 MB private memory, against 2.3 % and 51 MB for HWiNFO
(sensors-only) alone. (tpfan's `EC OBF` errors, about one a minute, went on at the same rate without HWiNFO:
the EC firmware drops a read now and then; see EC safety above.) It is plain Win32 with source-generated P/Invoke, so it can be
built with NativeAOT for a smaller footprint once the "Desktop development with C++" build tools are installed.

```powershell
powershell -ExecutionPolicy Bypass -File .\bar\install.ps1              # build, install to %LOCALAPPDATA%\Programs\tpfan-bar, start at logon
powershell -ExecutionPolicy Bypass -File .\bar\install.ps1 -Aot         # the same, NativeAOT
powershell -ExecutionPolicy Bypass -File .\bar\install.ps1 -Uninstall
```

## Long-load boost (FanBoost)

A mode can have a `FanBoost`: a speed above the top step, for when the CPU stays at its temperature limit (a long
build, or a core held at the limit by a long single-threaded job), never for bursts. The default config gives it to
Maximum, at full speed (**6300 rpm**), above that mode's 5300 rpm step:

- **On** after the smoothed Tctl has been ≥ 97 °C for 30 s. Time below counts back down instead of resetting, so a
  short dip delays the boost without starting over.
- **Stays on** at least 120 s, so it never comes on for a few seconds and goes away again.
- **Off** (back to the top step, then down as usual) after 30 s, counted the same way, below 90 °C. With more cooling
  the CPU boosts higher and stays at its limit (99 °C), so it lasts as long as the work does.
- Switching to a mode without `FanBoost` ends it at once; so do display off, suspend and sleep. The 5 s EC back-off
  after a dropped read (about once a minute under load) keeps it, and the step, or the fan would swing down and back
  up.
- Optional `Load` and `ExitLoad` (% of all threads busy, from `GetSystemTimes`) add a load condition: on only with
  the load ≥ `Load`, off also when it drops below `ExitLoad`. It was tried at 70/60 %: one thread held at 100 °C by
  Windows Update (23 % load) then got no boost, so the default config leaves them out.

`status.txt` shows ` boost=<s>/30s load=<%>` while it builds up and ` boost=on` while it runs (the step is then
one past the top, e.g. `step=3/3`); the log has `boost` and `unboost` lines. tpfan-bar draws the rpm red.

```jsonc
"FanSteps": [ { "Ec": "7", "Duty": "9E", "Up": 95, "Down": 88, "Note": "5300 rpm" } ],
"FanBoost": { "Ec": "40", "Note": "6300 rpm", "Temp": 97, "AfterSec": 30, "MinSec": 120, "ExitTemp": 90, "ExitSec": 30 }
```

The boost is the `0x2F` value in `Ec` (`"40"` = full speed, 6300 rpm); it also takes a `Duty`, like a step.

### In-between speeds (Duty)

`0x2F` only gives 2200, 2500, 4200 and 6300 rpm, but the EC (an ITE IT8227, found by `tpfan sio` at Super I/O 0x4E)
drives the fan with a PWM duty at its register `0x1804`, reachable through I2EC with PawnIO's LpcIO module. At each
level the firmware steps that duty towards its rpm target, about one count every 50 ms (`tpfan duty-test`: 0x9E
reached 5100 rpm, then was back at 4200 within 3 s). Rewritten every 100 ms, the duty holds (`tpfan duty-hold`,
2026-11-26, 30 s each): 0x88 = 4817 rpm, 0x9E = 5320, 0xB4 = 5775, all within ±15 rpm, the firmware never more than 3
counts back, and no audible wobble.

So a step or boost with `"Duty"` sets `0x2F` to its level (`"Ec"`, 3..7) and a background thread rewrites the duty
every 100 ms, starting after the `0x2F` write: coming down from full speed, the firmware restarts the duty from about
0x3A (measured 2026-11-28). Every write is checked first: the I2EC address must read back as `0x1804` and the duty
must lie between 0x20 and the held one (or 0x90 if that is higher), so nothing is written if the EC is at a higher
speed. If the IT8227 isn't found, or the writes fail for a second, a step stays at its level (4200 rpm) and a boost
runs at full speed instead (logged). If tpfan stops or crashes, the
firmware is back at its own 4200 rpm target within ~3 s. None of it uses the ACPI EC ports, so it can't collide
with Windows' EC traffic. The EC refuses I2EC reads of its RAM (where its rpm targets are), so the targets
themselves can't be changed this way.

No speed between 4200 and 6300 rpm was found (2026-11-26, under a full load):

- Alternating `0x07` and `0x40` (`tpfan dither`, 0.5–2 s periods) doesn't average out: every switch restarts the
  EC's fan ramp, so the fan *slowed down* to about 2900 rpm.
- The EC reads only bits 0–2 of `0x2F` below `0x40` (`tpfan sweep`, `0x08`–`0x30`): `0x08`, `0x10`, `0x18`, `0x20`,
  `0x28`, `0x30` stop the fan like level 0, and `0x0B`, `0x0F`, `0x17`, `0x1F`, `0x27`, `0x2F` run at 4200 like 3–7.

## Config

```jsonc
{
  "SmoothSec": 6,      // Tctl averaging window (filters boost spikes)
  "UpDwellSec": 4,     // at most one step up every 4 s
  "DownHoldSec": 25,   // cooler than the step's Down for 25 s before stepping down
  "EmergencyTemp": 95, // raw Tctl for EmergencySec -> top step (capped at 97 in code)
  "EmergencySec": 5,
  "VerifySec": 5,      // how often 0x2F and RPM are read back (default)
  "QuietSec": 30,      // no EC access this long after display on / resume (default)
  "Steps": [           // Up must increase, Down < Up; Ec is the hex value for 0x2F
    { "Ec": "80", "Up": 0,  "Down": 0,  "Note": "BIOS auto" },
    { "Ec": "7",  "Up": 85, "Down": 78, "Note": "4200 rpm" }
  ]
}
```

A mode's `FanUp` / `FanDown` replace the last of these steps' `Up` / `Down`, and its `FanSteps` (same fields, plus an
optional `Duty`) are added above it.

Other ThinkPads use the same `0x2F` / `0x84` registers but different speed tables. Run `tpfan probe` first and
build the steps from what it measures.
