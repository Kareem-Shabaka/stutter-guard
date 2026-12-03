# Stutter Guard Legacy

[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)
[![.NET 6.0](https://img.shields.io/badge/.NET-6.0-purple.svg)](https://dotnet.microsoft.com/)
[![Sponsor](https://img.shields.io/badge/Sponsor-%E2%9D%A4-ea4aaa?logo=githubsponsors&logoColor=white)](https://github.com/sponsors/Kareem-Shabaka)
[![Patreon](https://img.shields.io/badge/Patreon-Support-FF424D?logo=patreon&logoColor=white)](https://patreon.com/StutterGuard)
[![YouTube](https://img.shields.io/badge/YouTube-48s%20Overview-FF0000?logo=youtube&logoColor=white)](https://youtu.be/hSQf3agqU3s)

## Average FPS is not what decides whether a game feels smooth - or whether real-time audio stays glitch-free.

Average FPS measures compute. It does not measure what happens when your mouse moves, a network packet
arrives, or an audio buffer runs, because none of that is compute. It is interrupt work, and Windows
delivers it to whichever core it likes - including the cores running your game or DAW. That is how a
fast machine still produces frametime spikes and audio dropouts.

**Stutter Guard measures per-core wake latency and pins each busy device (GPU, USB, audio interface,
network) to a dedicated first-thread core - keeping CPU 0/1 clear on every system, and keeping the
V-Cache CCD or P-cores free of devices on split-topology CPUs. Every change is journalled before it
runs, so you can revert all of it, even from Safe Mode.**

[![Download Stutter Guard Legacy](https://img.shields.io/badge/Download-Stutter%20Guard%20Legacy-2ea44f?style=for-the-badge&logo=windows&logoColor=white)](https://github.com/FeraVolt/stutter-guard/releases/latest)
[![Sponsor Stutter Guard](https://img.shields.io/badge/Sponsor%20on%20GitHub-%E2%9D%A4-ea4aaa?style=for-the-badge&logo=githubsponsors&logoColor=white)](https://github.com/sponsors/Kareem-Shabaka)
[![Support on Patreon](https://img.shields.io/badge/Support%20on-Patreon-FF424D?style=for-the-badge&logo=patreon&logoColor=white)](https://patreon.com/StutterGuard)
[![Watch 48s Overview](https://img.shields.io/badge/Watch-48s%20Overview-FF0000?style=for-the-badge&logo=youtube&logoColor=white)](https://youtu.be/hSQf3agqU3s)

This fork's `windows-legacy` branch adds support for older x64 Windows while retaining the Windows 10/11 paths. Windows 8.0 is experimental.
It preserves the WPF layout with classic system controls and ships as one self-contained `StutterGuard.exe`.
No installer, account or separate .NET 6 installation is required. Screenshots below are from the upstream Fluent UI.

![Stutter Guard Interrupts tab showing per-core topology plan for GPU, USB, audio, and NIC RSS](docs/images/app-interrupts.png)

### 48-second overview (with cited community benchmarks)

[![Watch the 48-second Stutter Guard overview on YouTube](docs/images/video-overview-thumb.png)](https://youtu.be/hSQf3agqU3s)

---

## The difference, in one table

| | Measures | Changes | Proves it helped | Reversible |
| :--- | :---: | :---: | :---: | :---: |
| **Stutter Guard** | **yes** | **yes** | **yes, per row** | **completely** |
| LatencyMon | **yes** | no | - | - |
| Process Lasso / IRQControl | no | **yes** | no | partially |
| "Optimiser" suites | no | **yes** | no | rarely |

Most tools do one half of the job. Monitors tell you something is wrong and change nothing. Tweakers
change things and cannot tell you whether it worked. Stutter Guard measures per core, moves devices
accordingly, states the evidence behind each change, and hands you a script that undoes all of it.

---

## Everything it does for you

| Benefit | What makes it true |
| :--- | :--- |
| **Busy devices stop competing on the same cores** | Device interrupts are pinned to dedicated first-thread cores ranked by measured wake latency. On AMD dual-CCD X3D parts the V-Cache CCD stays device-free; on Intel hybrid, P-cores stay clear; on single-CCD and classic CPUs, CPU 0/1 stay reserved and busy devices are spread across separate cores. |
| **Built for real-time audio (DAW / ASIO) as well as gaming** | Traces your active audio output back to its PCI or USB controller, gives it a dedicated first-thread core, disables USB selective suspend, USB 3 link power saving, PCIe ASPM, and deep C-states, and flags known-bad drivers so low-buffer audio stays free of wake-latency dropouts. |
| **You get a measured number, not a mood** | Each core is ranked by a short wake-jitter and speed benchmark, plus Windows' own scheduling hints - not by folklore about which cores are "better". |
| **Every change can be undone, from Safe Mode, without this app** | Each write is journalled to disk *before* it happens, and `undo-all.ps1` is regenerated on every flush. No app, no installer, no network. |
| **A Windows update cannot silently keep your tweaks reverted** | Driver fingerprinting notices when an applied tweak was reset, names it on the Home screen, and re-applies it in one click - from the recorded factory value. |
| **You see why something is greyed out** | Every tweak carries `Evidence` (Measured / Documented / Anecdotal) and a `Cost`. Anecdotal tweaks appear only in the `Everything` tier. Unclassified ones are not selectable at all. |
| **Nothing is installed behind your back** | One `.exe`. No installer, no service, no tray icon, no updater, no bundled cleaner. The only thing it can leave running is a scheduled task you tick yourself, and it is journalled like everything else. |
| **Known-bad drivers are identified, not guessed at** | Installed driver versions are matched against a catalogued set of regressions using the same identifiers Windows itself matches on: hardware ids, compatible ids, and instance id. |
| **Network work lands where its interrupts do** | The adapter's receive-queue keywords are derived from the same processor span as its interrupt mask, so a receive queue's DPC lands on the core that services its ISR. |
| **Five areas, one contract** | Interrupts, power plan, network link, GPU driver keys, and background tasks. Every row across all five states what it does, why it works, what it costs, and what can break. |

---

## The numbers, with their conditions

Every figure on this page names its instrument. No exception, because a number without one is a
number you have to take on faith - which is what "snake oil" means.

**The mechanism, measured.** A ready thread waiting on a processor reserved for interrupts waits a
median of **782 µs** while synthetic load holds those cores busy. The same thread on a processor with
no device pinned to it waits **8.9 µs**. A control processor, never loaded, stayed at 10.7 µs - which
is what makes this a locality result and not just a busy machine.

> 2,400 wake-ups per cell, two rounds, arm order rotated, load held at seven threads in both arms,
> placement verified by per-processor utilisation. Ryzen 9 9950X3D. [Full method and limits.](docs/MEASUREMENT.md)

**The plan, verified on real hardware.** Over 3 h 51 min of desktop idle with the three displays at
240 / 120 / 60 Hz: every one of the **297 interrupts** recorded was serviced on **CPU 18**, the core
the plan gives the USB input controller. The V-Cache CCD took **zero**. Fourteen of 32 processors took
no interrupt and no DPC at all. **No DPC reached 250 µs** out of 2,775,336.

![A LatencyMon report from the reference machine after four hours of idle: 63.70 µs highest interrupt-to-process latency, 239.49 µs highest DPC](docs/images/app-214731.png)

*The result that plan produces. That is the target rather than the problem: the case this app is for is
the one where a ready thread on a busy core waits 782 µs instead of 8.9 µs - a factor of about 90,
measured, with the method below.*

---

## Independent community results

Reports published by users on separate hardware, with direct links to each original thread:

| System | Workload / Instrument | Reported Result | Source |
| :--- | :--- | :--- | :--- |
| **Ryzen 7 9800X3D** (single CCD), X870E, **RTX 5090**, Realtek 5GbE, 1000 Hz dongle, Win 11 25H2 | **LatencyMon** (idle, 1000 Hz gamepad on) & **CapFrameX** (6-run sessions vs. calibrated noise floor, *Forza Horizon 6* 4K) | CPU 0 DPC share **95.2% → 6.1%** (0 ISRs on CPU 0); Interrupt-to-DPC peak **502.9 → 90.7 µs (-82.0%)**; `ndis.sys` **271.7 → 60.2 µs (-77.8%)**; *FH6* 4K 0.1% Low **68.1 → 74.8 FPS (+9.8%)** stock and **76.2 → 80.7 FPS** OC; 0 regressions in 3DMark | [@DzmitryB — Issue #1](https://github.com/Kareem-Shabaka/stutter-guard/issues/1) |
| **Ryzen 7 9800X3D** + **8000 Hz** keyboard & mouse | **LatencyMon** | Interrupt latency **~60 µs → ~10 µs**; highest interrupt latency **645 µs → 110 µs (-82.9%)** | [u/Gijs007 — r/overclocking](https://www.reddit.com/r/overclocking/comments/1xt3flf/comment/19shx4waw6s4i/) |
| Fresh debloated Windows 11 install | **LatencyMon** & in-game **1% Lows** | Average interrupt latency **280 → ~50 µs**; DPC execution **330 → ~220 µs**; ISR **15 → 5 µs**; **~5% improvement in 1% lows** across games | [u/Educational-Lynx1413 — r/overclocking](https://www.reddit.com/r/overclocking/comments/1xtyfmk/comment/19siw2uzyl0wy/) |
| Dual-CCD Ryzen + USB audio / hardware interface (already 80% manually tuned + Process Lasso) | **Real-time Audio / DAW** & `Wdf01000.sys` | Per-controller USB pinning reined in `wdf.sys` spikes; lowered audio software buffer from **3072 → 2048** with zero pops or crackling | [u/magicmasta — r/overclocking](https://www.reddit.com/r/overclocking/comments/1xt3flf/comment/19shyicz056g0/) |

> *"I had already manually done 80% of what this tool advises, but the CPU DPC benchmark and subsequent driver-CPU pairing based on those results actually reigned in my `wdf.sys` problem... I finally was able to lower my largest audio software buffer in my signal chain from 3072 → 2048 without triggering pops/crackling."* — [u/magicmasta](https://www.reddit.com/r/overclocking/comments/1xt3flf/comment/19sgvh2yjr1lu/)

> *"IT IS OPEN SOURCE. You can read every line... I did exactly that, at commit `8c783a4`, and it took me MINUTES. No hidden network calls, nothing sent without you pressing a button, Defender / firewall / Windows Update untouched, storage controllers left out of the affinity changes, no injection, no credential access."* — [u/Gen3tics (independent source audit)](https://www.reddit.com/r/overclocking/comments/1xtyfmk/comment/19sjohm6bxdk5/)

Have before/after LatencyMon, CapFrameX, or DAW buffer numbers on different hardware? Share them in [Discussions #2](https://github.com/Kareem-Shabaka/stutter-guard/discussions/2).

---

## Which measurements move, and which cannot

The question that comes up most is a throughput benchmark before and after - Cinebench, 3DMark, a
Y-cruncher run. Those will show **no change**, and knowing why is the point of this section.

A throughput benchmark saturates a workload and asks how much work completed. Interrupt placement does
not change how many cores you have, what they clock to, or how many instructions they retire per second.
It changes **which processor performs device work**, and therefore **how long a ready thread waits** before
it gets one. That is a tail, not a rate.

| Instrument | Measures | Does this app move it? |
| :--- | :--- | :--- |
| Cinebench / 3DMark / Y-cruncher | Work completed under saturated load | **No.** Same cores, same clocks, same throughput |
| LatencyMon "highest interrupt to process" | One outlier across a whole run | Only if the outlier was itself a placement problem |
| **Core wake latency** (`tools/WakeProbe.cs`) | How late a ready thread runs | **Yes - 782 µs to 8.9 µs median**, measured, control core proving locality |
| **1 % / 0.1 % frame times** | The worst frames in a play session | **Yes**, when the stutter was device work or wake stalls hitting a render thread |
| **Real-time audio dropouts (DAW / ASIO)** | Buffer underruns, clicks and pops | **Yes**, when dropouts come from USB/PCIe power-saving wakes, deep C-states, or shared IRQ cores |
| Average FPS | Throughput while frames are steady | Only if it was already losing frames to stalls |

The measured result above is a **wake latency** figure, stated with its load condition, because that is the
quantity placement changes. A throughput number would be the wrong instrument for this claim - not a
weaker one.

**Can it cost throughput?** Only by misconfiguration, and the app refuses or states both cases: a
background mask that would leave fewer than four processors is not written at all, and the power tiers
print what they cost (a C1 cap trades some idle headroom for a flatter wake-up). On the `Safe` tier,
nothing here raises a clock, lowers a power limit or removes a core from the scheduler.

---

## What it costs

- **Idle power rises.** A desktop CPU held at C1 draws roughly 15-20 W more, and core parking stays off
  on `TunedUltimate`.
- **Interrupt-affinity and MSI changes need a reboot.** Both are read when the device starts.
- **The `Aggressive` cleanup tier removes features.** It disables Windows Search indexing and the Windows
  troubleshooting services. `Safe`, the default, touches neither.
- **Reference figures come from one machine.** Every measurement was taken on the hardware documented in
  [docs/MEASUREMENT.md](docs/MEASUREMENT.md); the community reports above cover other systems.

---

## Install in three steps

**1. Build and verify.** Run `build.cmd` with the .NET 6.0.428 SDK on `PATH`, or get the legacy
build and its checksum from the [fork's releases](https://github.com/FeraVolt/stutter-guard/releases) if published:

```powershell
certutil -hashfile .\StutterGuard.exe SHA256
```

**2. Run it.** Windows asks for administrator rights, because interrupt and power settings are machine
scope. The EXE contains its own .NET runtime and unpacks native libraries at launch.

**3. Press a button that says what it does.** It scans first and changes nothing until you do. Every
action states what it is about to change, and states both counts before a tier switch.

Use a fully patched x64 system and the compatible Visual C++ 2015–2019 x64 Redistributable.
See [Microsoft's .NET installation guide](https://learn.microsoft.com/dotnet/core/install/windows) for Windows 7 SP1 prerequisites.
The PowerShell 2 fallback requires the .NET Framework 3.5 Windows feature (called 3.5.1 in Windows 7).
The optional logon timer task needs 64-bit .NET Framework 4.x; it is unavailable when the framework is missing. The main EXE does not require it.
.NET 6 is end-of-life. This build does not support 32-bit Windows.

| Windows (x64) | Runtime verification |
| :--- | :--- |
| 8.1 | The standalone EXE launched and completed a read-only scan on Windows Embedded 8.1 Industry Enterprise (build 9600). No live tweaks were applied. |
| 7 SP1 | Version-specific rules tested with simulated profiles; standalone EXE not tested on this OS. |
| 8.0 | Version-specific rules tested with simulated profiles; standalone EXE not tested, and Windows 8.0 was not on Microsoft's .NET 6 support list. |
| 10 / 11 | Version-specific rules tested with simulated profiles; this legacy build was not separately run on these OS versions. |

---

## How CPU interrupt affinity, MSI mode, and NIC RSS reduce stutter

Windows routes a device's interrupt using two documented mechanisms: the device's *Affinity Policy* and
its *MSI* properties, both read when the device starts. One affinity mask applies to all of a device's
interrupts; per-message targeting is reachable only from the driver.

Stutter Guard separates the two placements that decide your frame time:

1. **A pool of cores is protected** and never receives a device: CPU 0 and its SMT sibling, plus, on
   AMD dual-CCD 3D V-Cache parts, the whole V-Cache CCD.
2. **Each busy device gets a core** - GPU first, then the controller your mouse is on, then your audio
   path, then the network adapter, then remaining USB controllers. One core per device, first thread
   only, so an SMT sibling never halves a device's core.

### Why not just move the processes?

Because the scheduler has no interrupt-load heuristic. A process's affinity is a request, and a full
mask restricts nothing. Placement of the **devices** is what holds.

### Already tuned it by hand?

Choose `Keep pins that follow the rules`. A device already sitting on an allowed core stays exactly
where it is; only the rest are placed.

---

## Two Windows scheduling paths: Tuned Ultimate vs Balanced

| Path | Choose it when | What the app does |
| :--- | :--- | :--- |
| **Manual affinity** (Process Lasso, or this app alone) | You want device placement enforced | Parking off, tuned power plan, devices on their own cores |
| **Windows-managed placement** | You would rather Windows and the driver decided | Balanced plan, device power settings only |

The app never mixes them silently. The Power screen states which one you are choosing and what it
commits you to.

---

## Supported CPUs and hardware (AMD X3D, Intel hybrid, single-CCD)

| Family | Examples | Placement |
| :--- | :--- | :--- |
| AMD dual-CCD 3D V-Cache | 9950X3D, 9900X3D, 7950X3D, 7900X3D | Whole V-Cache CCD interrupt-free; devices on the second CCD |
| AMD multi-CCD | 5950X, 5900X, 3900X | Devices on the secondary CCD |
| Intel hybrid | 12th-15th Gen, Arrow Lake | P-cores for game threads; E-cores for network and audio |
| Intel classic | i7-7700K, i5-4690K | CPU 0/1 reserved; remaining cores stay available |
| Single-CCD | 7600X, 5600X | Interrupt affinity applies; rule generation reports nothing to separate |

Not supported: Windows on ARM, more than 64 logical processors, and forcing MSI or custom affinity onto
NVMe drives or PCIe root bridges - which the app refuses by design, because a wrong value there can stop
the machine starting.

### Intel hybrid placement in detail

On 12th-15th Gen and Arrow Lake, P-cores are held for game threads while E-cores take network, audio and
secondary USB, with three selectable `HybridDevicePolicy` modes: `EcoresForNetAudio` (default),
`PcoresWhenAvailable`, and `BenchmarkDecides`. On Meteor Lake and Lunar Lake the L3-less LP-E island cores
are excluded automatically whenever L3-backed cores exist. Classic non-hybrid Intel CPUs use the same
fallback as every other system: CPU 0 and its SMT sibling reserved, devices spread across separate cores.

---

## FAQ

**Will it trip anti-cheat?**
No. It changes no kernel code, loads no driver, and patches no binary. Vanguard, Ricochet, Easy
Anti-Cheat, BattlEye and Xbox Game Pass inspect none of the registry values or device properties this
app writes.

**Can it damage my hardware?**
No setting here raises voltage, clocks or power limits. The real cost is that some power-saving states
are disabled, so idle power draw and temperature rise - and the rows that cause that say so.

**What if it breaks Windows?**
Boot into Safe Mode and run `%ProgramData%\Stutter Guard\undo-all.ps1`. It restores the recorded
originals with no app and no installer. It is regenerated on every change, so it is never out of date.

**Is the download signed?**
Only if the release page says so. Check with `Get-AuthenticodeSignature .\StutterGuard.exe`: `Valid` means
signed, `NotSigned` means it is not, and Windows SmartScreen will warn accordingly. Every release also
publishes a SHA-256 generated from the exact bytes uploaded - that verifies the file arrived intact, but it
does not prove who built it, because anyone able to replace the download could replace the checksum beside
it. `sign.cmd` signs a local build when a certificate is available; `signtool verify /pa` is the check.

**Do I need Process Lasso?**
Not for device placement - device interrupts are placed by this app. On the **TunedUltimate** path
Windows core parking is off, so Windows also stops moving game processes between CCDs; something has to
place them (Process Lasso, or your own CPU Sets rule), and this app does not do that. On the **Balanced**
path Windows keeps placing games and nothing else is required.

**Does it phone home?**
Never on its own. The hardware report and feedback are off until you press the button, and both show
you the exact payload - destination, full text, every attachment and its size - before sending anything.
No destination is built into the program: an address is configured once on your machine, and with none set
the buttons say so and the report is saved to a file instead.

**Windows 10 or 11?**
Use the [upstream build](https://github.com/Kareem-Shabaka/stutter-guard/releases) for modern Windows.
On Windows 7–8.1, the tuned plan copies High Performance (or Balanced if High Performance is unavailable). The app checks settings against that plan before writing, and driver property changes take effect after a Windows restart. Fast Startup and the full RSS range are not offered on Windows 7; Windows 8/8.1 only offer RSS placement for a driver exposing the required controls. Legacy MSI changes are opt-in and require a driver-provided MSI value. The modern service-default catalog is not used to reset legacy service defaults.

See [`patches/README.md`](patches/README.md) for the fork's patch series and how to replay it over upstream `main`.

---

## Scope

What it measures and changes, and where that stops:

- **Interrupt rates, not DPC durations.** Kernel ETW duration tracing is not implemented yet. The app
  runs elevated and measures interrupt and DPC rates plus per-core wake latency rather than handler
  durations; a single long DPC seen in LatencyMon is not something it can attribute or explain.
- **Storage stays on Windows' default configuration.** NVMe, Intel Optane, SATA and RAID controllers keep
  their default multi-queue MSI-X setup. Their interrupt affinity and MSI mode are deliberately left alone
  to avoid boot and storage-I/O regressions.
- **Security and update components are never touched.** Windows Defender, Firewall, Exploit Protection and
  Windows Update keep their configuration permanently; their services and scheduled tasks are locked out
  of every cleanup tier.
- **Process priorities you set stand.** The app does not override High CPU or I/O priorities. Only Process
  Lasso's automated optimisers - ProBalance, SmartTrim and the like - conflict with fixed core placement,
  and the setup guidance turns them off.
- **Device placement, not firmware.** System Management Interrupts are raised below the operating
  system. No register, mask or power setting reaches them, so SMIs are reported as a remaining cause
  and nothing beyond that is claimed.
- **Placement, not compositor work.** Each attached display is composited at its own cadence, so a
  mixed-refresh-rate setup costs GPU work that no interrupt mask changes. The app reports the cost.
- **Reference figures vs. community reports.** The 782 µs → 8.9 µs wake-latency figure was measured on
  one reference pair (9950X3D, RX 9070 XT). Community reports above cover additional hardware (including
  9800X3D + RTX 5090 and 8000 Hz peripherals); magnitudes remain hardware- and driver-dependent.

---

## For developers

```powershell
dotnet build -c Release
dotnet run --project tests/DpcTweaker.SelfTest -c Release   # 1,476 assertions
build.cmd                                                    # publish\StutterGuard.exe
build.cmd --verify-repro                                     # prove two clean builds match
```

```text
src/DpcTweaker.Core/   engine, journal, catalog, interrupt planner - no UI, so it tests headlessly
  Infra/               journal, backups, undo-script generation, registry, scheduled tasks
  Interrupts/          affinity planner, core benchmark, interrupt check, overlap detector
  Tweaks/              the catalog: every tweak declares evidence, cost, risk and revert path
  Detection/           topology, PnP nodes, displays, services, scheduled tasks
src/DpcTweaker.UI/     view models and page composition
src/DpcTweaker.App/    WPF shell, navigation, styles
tests/                 dependency-free self-test executable
tools/                 the instruments behind the published numbers
docs/                  measurement method, architecture, release notes
```

- [CONTRIBUTING.md](CONTRIBUTING.md) - build, test, and the `Evidence` / `TweakCost` contract.
- [SECURITY.md](SECURITY.md) - private disclosure and security model.
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) - the transaction shape and why it is built that way.
- [docs/MEASUREMENT.md](docs/MEASUREMENT.md) - every figure above, its method, and its limits.

---

## Releases

- [v1.4.2](docs/releases/RELEASE_NOTES_v1.4.2.md) - current
- [v1.4.1](docs/releases/RELEASE_NOTES_v1.4.1.md)
- [v1.4.0](docs/releases/RELEASE_NOTES_v1.4.0.md) - superseded (see 1.4.1)
- [v1.3.0](docs/releases/RELEASE_NOTES_v1.3.0.md)
- [v1.2.0](docs/releases/RELEASE_NOTES_v1.2.0.md)
- [v1.0.0](docs/releases/RELEASE_NOTES_v1.0.0.md)

---

## Support and sponsorship

Stutter Guard is free and open source under GPL-3.0, with no telemetry, no account, and no paywall.

Sponsorship funds independent test hardware (Intel hybrid, NVIDIA GPUs, and audio interfaces), Windows
driver-regression testing, and ongoing maintenance. Commercial licensing for closed-source distribution or
bundled deployment is also available on request — see [COPYRIGHT](COPYRIGHT).

[![Sponsor Stutter Guard on GitHub](https://img.shields.io/badge/Sponsor%20on%20GitHub-%E2%9D%A4-ea4aaa?style=for-the-badge&logo=githubsponsors&logoColor=white)](https://github.com/sponsors/Kareem-Shabaka)
[![Support on Patreon](https://img.shields.io/badge/Support%20on-Patreon-FF424D?style=for-the-badge&logo=patreon&logoColor=white)](https://patreon.com/StutterGuard)
[![Watch 48s Overview](https://img.shields.io/badge/Watch-48s%20Overview-FF0000?style=for-the-badge&logo=youtube&logoColor=white)](https://youtu.be/hSQf3agqU3s)

## License and discussions

GPL-3.0. See [LICENSE](LICENSE) and [COPYRIGHT](COPYRIGHT). Questions, hardware scans, and gaming/DAW benchmark results are welcome in [Discussions](https://github.com/Kareem-Shabaka/stutter-guard/discussions).

## Acknowledgments

Microsoft's Windows Internals documentation and the Windows Driver Kit for the interrupt and power
contracts; the LatencyMon author for the instrument that made the investigation possible; Bitsum's
Process Lasso and IRQControl, whose own documentation clarified what `AssignmentSetOverride` can and
cannot do; and the maintainers of the driver regression reports this catalogue draws from.
