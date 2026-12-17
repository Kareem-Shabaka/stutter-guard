# Stutter Guard — Audit & Remediation Changelog

Full record of the continuous audit run that took the codebase from **215 passing self-tests**
to **393**, with every build at **0 warnings / 0 errors**.

---

## Commits

| Commit | Scope |
|---|---|
| `48179a7` | `feat(core)`: transactional WAL journal, degraded latch, SMT-aware RSS, xHCI escalation |
| `4515f1a` | `fix(core)`: harden WAL, gate degraded journal, SMT-correct RSS & interrupt checks, journal System Protection |
| `c9d38aa` | `feat(timer)`: rebuild `DpcTimerRes` with verified exit codes; fix driver-version misdetection; audit unread subsystems |
| `4822fb9` | `feat(engine)`: drift detection across all hardware-bound tweaks with 1-click auto-heal |

Baseline before the audit: `b4f7e45`.

---

## Wave 1 — Transactional Write-Ahead Durability

| # | Bug | Fix | Where |
|---|---|---|---|
| F2.1 | Journal flushed **after** the mutation: a crash left the system changed with no record | Each tweak runs in a `JournalTransaction`; `RecordOriginal` writes `journal.json` **before** the change | `Journal.cs:201`, `Engine.cs:139` |
| F2.2 | A corrupt journal silently regenerated `undo-all.ps1` from the empty document, destroying the only out-of-app restore path | `IsDegraded` latch: `Save`, `ClearAll` and `WriteUndoScripts` all refuse | `Journal.cs:179`, `JournalRestorer.cs:244` |
| F2.3 | Journal and undo script could drift apart between save points | `SidecarWriter` rewriters `undo-all.ps1` on every flush | `Engine.cs:24` |
| F2.4 | A failed tweak (e.g. `schtasks` Access Denied) left phantom entries in the undo script | `RollbackTransaction` removes exactly what the transaction added | `Journal.cs:240` |
| F2.5 | `power.plan` was a pseudo-id no `ITweak` owned, so `plan-created` could never be reverted | Bound to `power.active`; `RebindTweak` migrates orphans on startup | `Power.cs:304`, `Engine.cs:62` |
| F2.6 | `sc.exe config` writes `Start` only — a *delayed* auto service came back plain auto | `SplitJournal` + `RestoreDelayedAutostart` restore both halves, in-app and in the generated script | `Cleanup.cs:147`, `JournalRestorer.cs:94` |
| F2.7 | Every PnP export name was truncated at 150 chars, cutting the `Affinity Policy` vs `MessageSignaledInterruptProperties` suffix | 8-char FNV-1a hash appended past the cap | `BackupSet.cs:105` |
| F2.8 | `New-Item -Path` (wildcard-expanding) in generated PowerShell | `-LiteralPath` | `JournalRestorer.cs:141` |
| F2.9 | `RegistryValueKind.None` could not round-trip | Recorded as raw hex | `RegistryOps.cs:21` |

---

## Wave 2 — Affinity, RSS, Timers

| # | Bug | Fix | Where |
|---|---|---|---|
| F1.4 | `*MaxRssProcessors` counted **logical** processors while the code treated it as cores: 2 queues over `[20,22]` landed on LPs 20+21, the two threads of **one** core | `RssPlan` computed from real topology | `AffinityPlanner.cs:401`, `Interrupts.cs:136` |
| F1.5 | An xHCI root hub carrying both the mouse and the default USB DAC got one core | Escalates to 2 cores **when cores are spare**, with a budget guard so no other device is pushed into sharing; plan notes say to move the DAC | `AffinityPlanner.cs:290` |
| F1.2 | 7800X3D/9800X3D reported as generic "Single CCD" | `IsSingleCcdVCache` (single L3 ≥ 64 MB) + name fallback | `CpuTopology.cs:54` |
| F3.2 | `timerres.c` discarded the granted resolution | `NTSTATUS` checked (exit 3), `actual > wanted + 100` (exit 4) | `timerres.c:99` |
| F3.3 | `<Arguments>` matched as raw XML text; any reformat read as "not applied" | Proper `XDocument` parse | `BootTasks.cs:145` |

---

## Wave 4 — Severity 1 & 2 blockers

| # | Bug | Fix | Where |
|---|---|---|---|
| #1 | A journal with `"Originals": null` deserialized *successfully* then threw `NullReferenceException` on first read — the app showed "The scan failed" and never started | Coalesce `Originals`/`Applied`/`State` after deserialize | `Journal.cs:136` |
| #2 | `Flush()` swallowed save failures, so a full disk meant mutating the system with no durable record | Throws inside a transaction; logs outside one | `Journal.cs:201` |
| #17 | ~140 rewrites of a 20 KB `undo-all.ps1` per apply | JSON WAL per entry, sidecar once per tweak | `Journal.cs:293`, `Engine.cs:165` |
| #3 | No single-instance guard: two copies each held their own journal snapshot and the last save dropped the other's before-states | `Local\` mutex + activate event; `--agent` bypasses it | `App.xaml.cs:63` |
| #4/#5 | `IsDegraded` was invisible and `Save` still overwrote the journal | Safety-page caution card naming the `.broken-*` file, **Start a fresh journal** button, `Save` refuses while degraded | `Pages.cs:623`, `Journal.cs:179` |
| #6 | The interrupt check summed only first threads, reporting "hardly any network interrupts" while RSS ran on the siblings | `CpusFor` expands to every thread of the assigned cores | `InterruptCheck.cs:38` |

---

## Wave 5 — Subsystem audit

| # | Bug | Fix | Where |
|---|---|---|---|
| #18 | Shipped `DpcTimerRes.exe` predated its own source (no C toolchain on the machine) | Rebuilt as a 6.6 KB managed twin via in-box `csc.exe`; verified exit codes 0/3/4 live; `timerres.c` kept as the native reference | `timerres.cs`, `Assets\DpcTimerRes.exe` |
| W5.1 | `NormalizeVersion` treated *any* version starting `30./31./32.` as NVIDIA — Intel Arc (`32.0.101.x`) became `151.86` and AMD (`32.0.21025.x`) was mangled too | Require NVIDIA's `14`/`15` third component; match driver files from the start so `stornvme.sys` is not "nv" | `DriverAuditor.cs:265` |
| W5.2 | `EndsWith`/`StartsWith` matched **inside** a version component (`31.0.15.3118` "ended in" `1.18`) | Whole-component suffix/prefix comparison | `DriverAuditor.cs:213` |
| W5.3 | The first matching catalog entry won, so a `Critical` advisory could be shadowed by a `High` duplicate of the same driver | Most-severe match wins | `DriverAuditor.cs:89` |
| W5.4 | `ScanReport` shifted a nullable `Address`, printing blanks | Explicit null check | `ScanReport.cs:71` |
| W5.5 | `CancellationTokenSource` created per run and never disposed | `BeginRun()` disposes the previous one | `InterruptsPanel.cs` |

---

## Wave 6 — Drift detection & 1-click auto-heal

`TweakBase.Detect()` already turned "applied + live state no longer matches" into `Drifted`, so
drift was only ever *reported* per row. Wave 6 makes it actionable engine-wide.

| Feature | Where |
|---|---|
| `FindDrifted` / `DriftedCount` / `DriftedTweaks` — covers AMD GPU keys, MSI mode, interrupt affinity, NIC power & RSS keywords and `GlobalTimerResolutionRequests` in one pass, because each tweak reads its own state back | `Engine.cs:224` |
| `Heal` / `HealDrifted` — re-applies inside journal transactions. A second apply **does not duplicate** the baseline: `RecordOriginal` keeps the first entry per (tweak, kind, target) | `Engine.cs:290` |
| Safety-page drift banner with **Re-apply drifted tweaks** | `Pages.cs:701`, `MainWindow.xaml` |
| `DriftedCount` surfaced on the shell status line | `MainViewModel.cs` |

---

## Wave 7 — Release

- `dotnet publish -c Release` → `publish\StutterGuard.exe` (65 MB, self-contained, all fixes baked in).
- Live `C:\ProgramData\Stutter Guard\journal.json` and `undo-all.ps1` verified **byte-identical**
  to `PreAuditBackup` (SHA-256 `C1AA45E5…` / `3FA4B048…`), 87 original states intact.
  Every test redirects `Paths.DataDir` to a temp folder and restores it in `finally`.

---

## Wave 8 — 12-Topology Simulation Matrix & DriverAuditor Stress Suite

Two real bugs found by the new tests, plus the harness itself. Test count 450 → 570.

### Bugs found and fixed

| # | Bug | Fix | Where |
|---|---|---|---|
| W8.1 | `NormalizeVersion` treated **any** `nv*` driver file as an NVIDIA *display* driver. `nvraid.sys` / `nvstor.sys` are storage drivers, and their `10.0.19041.1234` was mangled into a fabricated `904112.34` — which would then be compared against display-driver advisory versions. | The loose file-name fallback is gone. Translation now requires the third version component to be exactly `14` or `15`, which every real NVIDIA display driver uses and no storage driver does. | `Catalog\DriverAuditor.cs:269` |
| W8.2 | **22 of the 77 driver-catalog rules can never fire in a real scan.** The auditor is complete (all 77 fire when handed a matching device), but it is driven from `profile.Gpus` + `profile.Devices`, and `PciScanner` emits only `PCI\` nodes. The 22 rules for USB (9), SWC (6), ROOT (3), HDAUDIO (2) and ACPI (2) devices have nothing to match. | **Fixed in Wave 14.4 (see 14.4 below).** `PciScanner.Scan` now returns a `PnpNode` for every present node with hardware ids, non-PCI included, and `DriverAuditor.Audit` runs a pass over `profile.PnpNodes` after the PCI devices, so the 22 non-PCI rules have nodes to match. | `Detection/PciDevices.cs:320`, `Catalog/DriverAuditor.cs:61`, `Detection/SystemProfile.cs:86`; test `tests/DpcTweaker.SelfTest/Program.cs:3174` |

### Part 1 — DriverAuditor stress suite (new tests)

- **Vendor collision matrix**: NVIDIA `32.0.15.6094 → 560.94`, `31.0.15.3118 → 531.18`, `32.0.14.7212 → 472.12`; Intel Arc `32.0.101.5186`, AMD `32.0.12019.1028` / `31.0.24033.1003`, `stornvme.sys`, `nvraid.sys`, `nvstor.sys` all provably *untranslated*.
- **Component-boundary traps**: a rule for `1.18` must not match `.3118`; `24.1` must not match `24.10` or `24.11`; `1.1` must not match `11.1`.
- **Hostile input fuzz**: null / empty / whitespace / non-numeric (`v1.0-beta`) / zero (`0.0.0.0`) / 400-char versions, OEM suffixes (`32.0.15.6094 (WHQL)`), full `\SystemRoot\...DriverStore\...` and `\\?\` paths, empty and null device lists — zero exceptions, and a DriverStore path still matches its base file name.
- **All 77 catalog rules exercised**: each entry's own hardware pattern and first bugged version are fed through `IsHardwareMatch`, `IsVersionBugged` and the full `Audit()` path. 77/77 matcher-reachable, 77/77 audit-reachable, 55 PCI + 22 non-PCI.

### Part 2 — 12-topology hardware simulation matrix

| # | Topology | Key asserted invariants |
|---|---|---|
| 1 | 9950X3D / 7950X3D — 16C/32T, 96 MB CCD0 + 32 MB CCD1 | CCD0 (LPs 0–15) gets **zero** interrupts; everything lands on 16–31; RSS too |
| 2 | 9900X3D / 7900X3D — 12C/24T asymmetric 6+6 | CCD0 (LPs 0–11) clean; 6 free cores vs 8 device slots → sharing on CCD1 only, GPU never shares |
| 3 | 9800X3D / 7800X3D — 8C/16T single-CCD V-Cache | `IsSingleCcdVCache`, `CpuKind == "Single CCD with 3D V-Cache"`, CPU 0 + top game cores protected |
| 4 | 9950X3D SMT **off** — 16C/16T | `SmtEnabled == false`; RSS 1 processor/core, contiguous 2-LP span, no SMT doubling; masks valid 8-byte LE |
| 5 | i9-14900K — 24C/32T hybrid | 2 threads on P-cores / 1 on E-cores handled by `RssFor` **and** `InterruptCheck.CpusFor`; Balanced parking preserved |
| 6 | Core Ultra 9 285K Arrow Lake — 24C/24T, no HT | hybrid + no SMT ranks cleanly; unequal L3 does not fake X3D |
| 7 | 4C/8T and 4C/4T extreme starvation, 6 devices | no exception, nothing on core 0, GPU never shares, graceful sharing |
| 8 | LP 63 boundary & >64-LP multi-group | `1UL << 63` → `00 00 00 00 00 00 00 80`; bit 31 unsigned-correct; 128-thread read-only |
| 9 | Dual GPU: Radeon iGPU + discrete RX 9070 XT | discrete takes slot 0; iGPU ranked below |
| 10 | Crowded USB/PCIe: 2 mouse hubs + shared hub + 2 NVMe + bridge | NVMe/bridges untouched, shared hub escalated to 2 cores, no device pushed into sharing |
| 11 | Laptop / battery | CurrentActive plan, Laptop preset, no DC forcing, desktop-only settings excluded, timer task off by default |
| 12 | Hostile device nodes | keyless device, line-based IRQ, bare NIC, code-10 device, 0-mask pin, empty queue options — no throws |

### Verification

```
dotnet build -c Release   →  0 Warning(s), 0 Error(s)
--selftest                →  570 passed, 0 failed
dotnet publish -c Release →  publish\StutterGuard.exe refreshed
```
---

## Wave 9 — Configurable hybrid P/E placement (the 12700K report)

A user on an **i7-12700K** reported that the 2-minute core benchmark told them to put their Intel
I210 NIC on E-cores while GPU and USB stayed on P-cores. Reproduced exactly on a synthetic Alder
Lake 8P+4E topology. The behaviour was working as designed — but the design silently overrode the
benchmark the user had just run, and never said why.

Preferred() hard-coded "GPU and Input want P-cores, everything else wants E-cores", so a measured
P-core that woke up 3 µs faster could never win for the NIC, and three P-cores sat idle while audio
and network were pushed onto the 4-core E-cluster across the ring.

### New option: HybridDevicePolicy (Interrupts screen, hybrid CPUs only)

| Mode | Behaviour |
|---|---|
| **EcoresForNetAudio** *(default, unchanged)* | GPU + mouse on P-cores; audio, network and secondary USB on E-cores. Maximum game isolation. |
| **PcoresWhenAvailable** | Keeps CPU 0/1 plus 4 P-cores for the game, then uses spare P-cores before spilling onto E-cores. |
| **BenchmarkDecides** | No P/E preference at all: pure measured ranking, E-cores included. |

On a 12700K this changes the NIC from *E-cores 17,18* to *spare P-cores* under the middle mode, and
under BenchmarkDecides it follows whichever cluster the benchmark actually measured as steadier.

### Explicit P/E reasoning on every row

HybridNote() appends to each assignment's reason on a hybrid CPU:

> Placed on E-core(s) (LP 17,18) to keep P-cores free for game threads — switch 'Hybrid CPU
> placement' in Interrupts options if you prefer P-cores or benchmark-only ranking.

or simply Placed on P-core(s) (LP 6). No hybrid owner has to guess again.

### Files

| Change | Where |
|---|---|
| HybridDevicePolicy enum + HybridGamePoolPcores | src/DpcTweaker.Core/Interrupts/AffinityPlanner.cs:19, :144 |
| PreferredPredicate — the P/E rule, now policy-driven | src/DpcTweaker.Core/Interrupts/AffinityPlanner.cs:551 |
| HybridNote — per-device P/E explanation | src/DpcTweaker.Core/Interrupts/AffinityPlanner.cs:619 |
| Persisted option (defaults to EcoresForNetAudio) | src/DpcTweaker.Core/Tweaks/Options.cs:124 |
| Options-panel choice, hidden unless IsHybrid | src/DpcTweaker.UI/InterruptsPanel.cs:142, :162; src/DpcTweaker.App/MainWindow.xaml:304 |
| Engine passes the option into the plan | src/DpcTweaker.Core/Engine.cs:87 |

### A latent bug fixed while building it

The first cut stored the P-core id set in a [ThreadStatic] field. Two concurrent Plan() calls —
a UI refresh plus a background heal — would have clobbered each other's set and produced wrong
P/E notes. Replaced with an explicit parameter threaded through Assign().

### Tests: 12700K (8P+4E) and 12600K (6P+4E)

30 new assertions in Wave 9, covering all three policies on both CPUs, plus:
- EcoresForNetAudio: GPU/Input on P-cores, audio/NIC on E-cores, only CPU 0/1 + top-2 reserved.
- PcoresWhenAvailable: 12700K puts NIC **and** audio on spare P-cores; 12600K fits 3 devices on its 3 free P-cores and spills only the fourth.
- BenchmarkDecides: follows the measured order both ways — P-cores steadier → NIC on P; E-cores steadier → GPU takes an E-core on merit and the NIC spills to P once the 4-core E-cluster is consumed.
- Note text asserted for both the E-core and P-core wording.
- Option defaults and With() copy semantics.

### Verification

```
dotnet build -c Release   →  0 Warning(s), 0 Error(s)
--selftest                →  600 passed, 0 failed
dotnet publish -c Release →  publish\StutterGuard.exe refreshed
```
---

## Wave 10 — Three architectural hardware traps + 28-CPU simulation suite

### Trap A — false 3D V-Cache detection on Zen 5 Strix Point (fixed)

`VCacheGroup` only asked `big >= small * 3/2`. A **Ryzen AI 9 HX 370** has 4 Zen 5 cores with
**16 MB** L3 and 8 Zen 5c cores with **8 MB** — `16 >= 12`, so it was labelled a dual-CCD X3D part
and the app reserved its "V-Cache CCD" for the game.

Now a group only counts as V-Cache at **≥ 64 MB** (`CpuTopology.cs:58`), which every real X3D part
clears (96 MB single, 96/32 dual, 128 MB) and no non-X3D chip does. The chip is described honestly
instead: `HasAsymmetricL3` (`:66`) and a `CpuKind` that names both groups rather than claiming
"3D V-Cache" (`SystemProfile.cs:112`). Game threads still go to the larger-cache group — that
behaviour was already correct and is unchanged.

### Trap B — Intel LP-E island cores with no L3 (fixed)

Meteor Lake's 2 and Lunar Lake's 4 Low-Power Island E-cores sit on the SoC tile outside the ring bus
and report `L3Id == -1`. Nothing looked at that, so a NIC or mouse controller could be pinned there
and pay a cache-missing memory round trip on every interrupt.

`AffinityPlanner` now keeps L3-less cores out of the candidate pool whenever L3-backed cores exist
(`AffinityPlanner.cs:185`) and says so in the plan notes.

**A bug in the first implementation**, caught by the new Lunar Lake fixture: the pre-existing
starvation fallback (`free.Count < 2`) rebuilt the free list from *all* cores, silently undoing the
exclusion on a 4-P-core Lunar Lake — every device landed on LP-E. The fallback now relaxes the
*reservation* first while keeping the L3 rule, and only drops the rule when no L3-backed core is
left at all (`AffinityPlanner.cs:193`).

### Trap C — non-contiguous P/E numbering (verified, no change needed)

Arrow Lake interleaves P and E cores in LP order (P 0–1, E 2–17, P 18–23) with no HT. The planner
already grouped by `CoreId` and ordered by first thread, so it was correct — but untested. It is now
covered by a fixture and three assertions: hybrid + `SmtEnabled == false`, P-cores identified
wherever they sit, and GPU/mouse still landing on P-cores.

### The 28-architecture matrix

Table-driven, each entry built from a synthetic `SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX` buffer and
run through `AffinityPlanner.Plan` with a 14-device inventory:

| Group | Architectures |
|---|---|
| AMD 3D V-Cache | 9950X3D/7950X3D, 9900X3D/7900X3D, 9800X3D/7800X3D/5800X3D, 7600X3D/5600X3D, 9950X3D SMT-off |
| AMD standard / APU | 9950X/7950X/5950X, 9900X/7900X/5900X, 9700X/7700X/5800X, 9600X/7600X/5600X, 3900X/3950X quad-CCX, Ryzen AI 9 HX 370 |
| Intel hybrid w/ HT | i9-14900K/13900K, i7-14700K, i7-13700K/i9-12900K, i7-12700K, i5-14600K/13600K, i5-12600K/13400F |
| Arrow / Meteor / Lunar | Ultra 9 285K, 285K interleaved, Ultra 7 265K, Ultra 5 245K, Ultra 7 155H (+2 LP-E), Ultra 7 258V (+4 LP-E) |
| Homogeneous & boundaries | i9-10900K/10700K, i3-12100F/3300X, i5-9400F/9600K, Athlon 3000G, Threadripper 7970X (LP 63), Threadripper 7980X (2 groups) |

Universal invariants asserted on every applicable topology:
- CPU 0 **and its SMT sibling** are never assigned to any device.
- Every `AssignmentSetOverride` mask is non-zero, serialises to 8 bytes little-endian, round-trips
  through `AsMask`, and references only LPs `< LogicalCount`.
- Every `RssFor` span satisfies `0 <= Base <= Max < LogicalCount`.
- `InterruptCheck.CpusFor` never leaves `LogicalCount`.
- No exception from any topology × device-role × `HybridDevicePolicy` combination.

### Verification

``````
dotnet build -c Release   →  0 Warning(s), 0 Error(s)
--selftest                →  828 passed, 0 failed
dotnet publish -c Release →  publish\StutterGuard.exe refreshed
``````
---

## Wave 11 - MPO tweak removed, leftover override offered for removal

`graphics.mpo-off` was the one tweak in the app that was a **diagnostic workaround rather than a tune**.
It helped a handful of badly broken systems and gave other people flashing black screens, broken HDR and
broken FreeSync. An app should not switch that on.

### What changed

| Change | Where |
| :--- | :--- |
| `graphics.mpo-off` deleted, module removed from the engine | `Tweaks\Graphics.cs` (deleted), `Engine.cs:80` |
| `MpoOverride` finds leftover overrides from any source | `Tweaks\MpoOverride.cs` |
| `MpoOverrides()` / `RemoveMpoOverrides()` on the engine | `Engine.cs` |
| Home card: "Remove the override" / "Keep it" | `Pages.cs`, `MainWindow.xaml` |

### How the "ask" works

- **Detected:** `DisableOverlays` (what 0.7 set) and `OverlayTestMode` (the older community method) on
  `HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers`, plus `OverlayTestMode` on each GPU class key.
  `OverlayTestMode = 0` is the stock "overlays allowed" value and is not reported.
- **Asked, not done:** the Home card names every value found and where it came from, and only acts when
  the user presses **Remove the override**. It confirms first.
- **Reversible:** removal is an ordinary journal transaction. `RecordOriginal` captures the value before
  it is deleted, so Revert on the GPU screen (and `undo-all.ps1`) restores it exactly.
- **Not nagging:** **Keep it** is remembered in journal state, keyed to the exact values found. Change the
  override and it asks again.

### Tests (31 new, 828 -> 859)

- The catalog no longer contains any MPO tweak, and no tweak writes `DisableOverlays`.
- Detection accepts `DisableOverlays = 1` and `OverlayTestMode = 5`, rejects `OverlayTestMode = 0`, reports
  nothing on a clean machine, and survives an unreadable key without throwing.
- Removal runs end to end against a throwaway `HKCU` key: value found through the real registry read,
  deleted, baseline recorded as `1`, second scan clean, then `RevertAll` puts `1` back.
- `Keep it` is remembered for those values, a changed value asks again, and an empty finding set is never
  dismissed.

### Live-data note

While this was being built, the live journal on the test machine went from 87 to 86 originals. That was
**not** the test suite: re-running `--selftest` leaves `journal.json` and `undo-all.ps1` byte-identical and
adds zero log lines. The log shows `Reverted graphics.mpo-off` at 02:12:49 with exactly one applied entry
removed, which is a single-row Revert from the running v1.0.0 app (that build still had the row). Its
recorded original was `Existed: false`, so the revert correctly deleted `DisableOverlays` and left the
registry at the Windows default. `PreAuditBackup\journal.good.json` is untouched and still holds all 87.

---

## Wave 12 - latency triage: name the costs tweaks cannot remove

A live machine with every tweak applied still reported a **803.89 us DPC in `amdkmdag.sys`**. That is the
single most useful thing this project has learned about itself: interrupt pinning relocates a DPC, it never
shortens one. The app had no way to say that, so it kept implying the next toggle would help.

### What was added

| Change | Where |
| :--- | :--- |
| Display enumeration (mode + refresh per active display) | `Native\Displays.cs` |
| Rule engine that names un-fixable costs, with `AffinityCanFix` per finding | `Diagnostics\LatencyTriage.cs` |
| `Triage()` - 1 s DPC sample + display scan | `Engine.cs` |
| Home card "Costs tweaks cannot fix" + Check this PC | `Pages.cs`, `MainWindow.xaml` |

### The rules

- **Mixed refresh rates across displays (High).** Windows composites every attached display and the GPU
  driver services that in its own DPC. 240 / 120 / 60 Hz forces several cadences, which is a common cause
  of large `amdkmdag.sys` DPC times. Says plainly that no pin or registry value removes it.
- **Three or more displays (Medium).** Composite cost per wake-up.
- **DPC landing on a reserved game core (High, affinity CAN help).** Means the pins are not holding.
- **Sustained DPC load on the worst core (Medium).**

Every finding carries `AffinityCanFix`, and the UI states that the ones it cannot fix belong to the user.

### What it reported on the machine that prompted it

- Three active displays at **240 / 120 / 60 Hz** -> High, not fixable by the app.
- Per-core DPC showed **7.81 % on logical CPU 16** (first CCD1 core) and nothing on CCD0, which confirms
  the 9950X3D plan is doing its job: device DPCs are on the frequency CCD, the V-Cache CCD stays clean.
- Therefore the 803.89 us figure is **one long DPC, not a placement problem**. The honest answer is to
  match the display refresh rates or disconnect the spares, not to tune harder.

### Tests (29 new, 859 -> 888)

Mixed vs matching refresh, one/two/many displays, 0 Hz ignored, empty list, reserved-core threshold on
both sides, sustained-load detection, ordering, real enumeration, and `engine.Triage()` end to end against
a temporary data directory.

### Note on the shipped binary

This lands **after** v1.0.0 was published. It is not in the v1.0.0 binary and must not be republished under
that tag; it needs its own version.

---

## Wave 13 - the two months the changelog skipped, built as 1.1.0 and never released

Eight commits landed between this section's predecessor and the 1.1.0 binary - which was version-stamped and built locally, but never tagged, never pushed and never published as a release, so no user ever held it. Recorded here because
the alternative is an audit trail that stops exactly where the work started.

| # | Bug | Fix | Where |
|---|---|---|---|
| 13.1 | `REG_MULTI_SZ` elements containing a newline were split into several, so the journal held a before-state that was never on the machine and `undo-all.ps1` would write back corrupted data | A JSON array per value; the legacy form is still read | `Journal.cs` |
| 13.2 | The write-ahead file reached the OS cache, not the disk: a power cut could lose the record while the registry change survived - precisely what the WAL exists to prevent | `fsync` before the rename | `Journal.cs` |
| 13.3 | A second unreadable journal overwrote the first `.broken` copy in the same second, destroying the last resort | Collision-proof name | `Journal.cs` |
| 13.4 | The generated Process Lasso catch-all subtracted only the GPU's core, emitting `*.*,0,18-31` over 7 of the 8 interrupt cores (measured: 782 us median wake latency against 8.9 us) | `AffinityPlan.DeviceCpus` added; `SplitFor` subtracts every device LP and refuses to emit a useless mask | `Interrupts/AffinityPlanner.cs`, `Reports/LassoRules.cs` |
| 13.5 | Affinity syntax used commas where Bitsum needs semicolons - latent only while ranges stayed contiguous | `FormatCpus` separator | `Detection/CpuTopology.cs` |
| 13.6 | The app told users to disable thread priority boosts, which are Microsoft's documented +6 mouse and +8 sound wake boosts | Stopped recommending it | `Reports/LassoRules.cs` |
| 13.7 | No tweak declared what it costs, so no preset could be enforced in code | `TweakCost` on every tweak; Essential/Safe/Costly/Everything; community-only never selected below Everything | `Model/Tweak.cs`, `Model/TweakPreset.cs` |
| 13.8 | "Use this preset" only ticked boxes, so `Everything -> Safe` left the costly tweaks applied | `PresetTransition`: revert wins over tick | `Model/PresetTransition.cs` |
| 13.9 | Webhook summaries were base64 and contained replacement characters; the thing approved was not the thing sent | Plain text, a full preview, one payload sent once | `Reports/TelemetryClient.cs` |
| 13.10 | The restore point was taken after reverts had already run | Taken before any change | `UI/MainViewModel.cs` |

Shipped as **1.1.0**: 971 assertions at release. The instruments behind the numbers - `WakeProbe`,
`SpinLoad`, the latency and cold-wake probes, the A/B harness - are in `tools/`.

---

## Wave 14 - the catalogue that could not match, and the defaults that contradicted the evidence

| # | Bug | Fix | Where |
|---|---|---|---|
| 14.1 | Every AMD rule was unreachable. Rows store `"23.9.1 (31.0.21029.1006)"`; a machine reports `"31.0.21029.1006"`, and 7 components never equals 4 - measured 0 of 33 detected, so a bugged AMD driver reported as clean | `VersionForms` compares each form against each form | `Catalog/DriverAuditor.cs` |
| 14.2 | Rules were INF identifiers compared with device *instance* ids, a different string shape by definition. Nothing matched exactly, and the `Contains` fallback fired on the wrong device: the Realtek audio-component rule matched the Realtek Ethernet card | `Catalog/DriverMatcher.cs`: anchored glob over hardware ids, compatible ids and the instance id | `Catalog/` |
| 14.3 | Six rows list several ids with `;` and only the first could ever fire - 9 ids dead | Patterns split into their ids | `Catalog/DriverMatcher.cs` |
| 14.4 | The scan emitted only `PCI\\` nodes, so 22 of 77 rules could not fire on any machine, including one for a node present on a reference board | `PnpNode` for every node with hardware ids; audited after the PCI pass | `Detection/PciDevices.cs`, `SystemProfile.cs` |
| 14.5 | The action was computed by comparing the first number in the recommended text (23.12.1) with the WDDM build the machine reports (31.0.23013.1006), so an out-of-date AMD driver was told to **roll back** | `TryCompareLikeForLike`: only forms with the same component count | `Catalog/DriverAuditor.cs` |
| 14.6 | The reachability test fed each pattern back to itself and asserted 77/77 while a real scan reached 5 | Per-id Windows-shaped identifier lists, all 33 WDDM forms, all 9 secondary ids, two negative guards | `tests/` |
| 14.7 | Interrupt moderation was ticked on desktops and unticked on laptops - backwards, since the measured cost is desktop interrupts (about 88k/s off against about 6k at Medium) | Unticked everywhere, price stated in its own Cost field | `Tweaks/Network.cs` |
| 14.8 | Flow Control off was community-graded, given the cost `"None."`, and ticked by default | Unticked everywhere; the cost is now described | `Tweaks/Network.cs` |
| 14.9 | `PP_MclkDpmDisabled` could only confirm its own registry value, so a card stuck at a low memory clock looked like a success | Says the tick proves the value is set and nothing more | `Tweaks/AmdGpu.cs` |
| 14.10 | DPC durations were called "large" with no budget attached | Microsoft's documented 100 us per DPC and 25 us per ISR, quoted against every figure | `Diagnostics/LatencyTriage.cs` |
| 14.11 | SMIs - the one cause the OS cannot move - had no mention anywhere | A finding that appears only when there is DPC trouble, and says the app cannot measure them | `Diagnostics/LatencyTriage.cs` |
| 14.12 | The 5000 ms processor check interval governs core parking too, and was emitted on paths that leave parking on, deferring a parking decision by up to five seconds | `ParkingHeldOff` decides the target; stock 15 ms otherwise | `Tweaks/Power.cs` |
| 14.13 | The parking setting read as a benefit claim when its basis is the cold-wake tail, and neither architecture's commitment was stated on the plan row | Basis and commitment stated on both | `Tweaks/Power.cs` |
| 14.14 | RSS keywords described LPs 20-23 while the interrupt mask named only 20 and 22, so queues on 21/23 got their DPC on a different CPU from their ISR | `MaskCpus` is the RSS range; the mask, the display text and `DeviceCpus` all follow it; `Clamp` narrows a kept pin instead of widening it | `Interrupts/AffinityPlanner.cs`, `Tweaks/Interrupts.cs` |
| 14.15 | The NIC asked for two cores without looking at how many device cores existed | Two only when the budget can spare a pair after GPU, input and audio | `Interrupts/AffinityPlanner.cs` |

---

## Wave 15 - v1.4.1 to v1.4.2 + Hardening & Triage

### v1.4.1 - reporting, signing, packaging

| Change | Detail |
|---|---|
| **No base64 on a command line** | Every internal PowerShell call used `-EncodedCommand`. The bridge now writes a readable temporary `.ps1`, runs it, and deletes it afterwards. The built `DpcTweaker.Core.dll` contains 0 occurrences of `-EncodedCommand`. |
| **Signing wired end to end** | `sign.cmd` signs and timestamps a local build and verifies with `/pa`, exiting 2 when no certificate is configured. The release workflow signs before upload and fails the release if a configured identity does not verify. |
| **Reporting endpoint provisioned at build time** | `BuildSecrets.props` is git-ignored and filled from repository secrets. No address is compiled into the source tree; with none provisioned the app asks for one or saves the report locally. |
| **WinGet and Scoop manifests** | Both package manifests added, pinned to the 1.4.1 asset and hash. |
| **Reporting defects fixed** | Two committed webhook URLs were revoked and removed. A 404 now states that a publicly posted webhook is deleted permanently, and every https destination is redacted to its last path segment in the preview. |

Measured: **1,476 assertions, 0 failures** (1,438 at v1.4.0); 0 webhook-shaped URLs across 102 tracked
text files.

### v1.4.2 - support links and community results

| Change | Detail |
|---|---|
| **In-app support** | Direct **Support on Patreon** and **GitHub Sponsors** actions in the sidebar and Home screen, using high-contrast styles across light and dark Fluent themes. |
| **Repository sponsorship metadata** | `.github/FUNDING.yml` and `README.md` carry Patreon alongside GitHub Sponsors, with top-of-page download and support actions. |
| **Packaging and documentation** | Scoop and WinGet manifests, issue templates, real-time audio/DAW scope documentation, and the Interrupts topology screenshot. |
| **Independent community results** | Reports from a 9800X3D with 8000 Hz peripherals, a debloated Windows 11 install, and a dual-CCD Ryzen DAW system are linked from the README with instrument and source. |

Measured: **1,476 assertions, 0 failures**.

### Post-v1.4.2 hardening

| Commit | Change |
|---|---|
| `f10c994` | `ProcessOverlap` reads affinity through `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` instead of `Process.Handle`, which requests `PROCESS_ALL_ACCESS`; handles close on every path, and `IsShielded` survives a process that exits between the snapshot and the check. Triage reads Windows' `\Memory\Pages Input/sec` through PDH and fails closed - an unreadable counter stays null, never zero - and names a sustained hard-pagefault rate as memory pressure that affinity cannot move. The read-only BIOS checklist gains Zen 5 Latency Under Load, Zen 5 Gaming Optimizations, and CPU Speculative Store Modes. |
| `d5ae63d` | CI actions pinned to commit SHAs with a default-deny permission block and split least-privilege `build` / `release` jobs; `SECURITY.md` restored and linked from the issue templates; Scoop and WinGet manifests bumped to 1.4.2. |

Verification for the hardening commits:

```
dotnet build -c Release   →  0 Warning(s), 0 Error(s)
--selftest                →  1,507 passed, 0 failed
```

---

## Wave 16 - kernel ETW ISR/DPC tracing

Three feature commits added a native kernel ETW ISR/DPC tracer with a pure analyzer, wired its
measurements into the core benchmark and affinity planner, and added an on-demand 30 s driver
latency trace card on Home.

| Commit | Change | Where |
|---|---|---|
| `0bdce1f` | `feat(etw)`: zero-dependency native kernel ETW ISR/DPC tracer and analyzer | `src/DpcTweaker.Core/Native/EtwDpcTracer.cs`, `src/DpcTweaker.Core/Diagnostics/EtwAnalyzer.cs` |
| `5e7a452` | `feat(benchmark,planner)`: ETW stolen-time/wake de-contamination and unmovable-load penalty | `src/DpcTweaker.Core/Interrupts/CoreBenchmark.cs`, `src/DpcTweaker.Core/Interrupts/AffinityPlanner.cs` |
| `6be47d7` | `feat(ui)`: on-demand 30s ETW driver latency trace card on Home | `src/DpcTweaker.UI/Pages.cs`, `src/DpcTweaker.App/MainWindow.xaml` |

### Tracer and analyzer (`0bdce1f`)

| Change | Where |
| :--- | :--- |
| `EtwDpcTracer`: private real-time kernel logger session `StutterGuardDpcTrace` (PerfInfo provider, DPC and interrupt flags, raw QPC timestamps, 500,000-sample retention cap); fails closed with a reason on non-Windows, 32-bit, no elevation, layout mismatch or refused session | `src/DpcTweaker.Core/Native/EtwDpcTracer.cs` |
| `EtwAnalyzer`: PerfInfo payload parsing for ThreadDPC (66), ISR (67), DPC (68) and TimerDPC (69); module-range driver resolution; Movable/Unmovable/Unknown classification; per-driver and per-CPU summaries; exact QPC interval overlap; module-table parsing | `src/DpcTweaker.Core/Diagnostics/EtwAnalyzer.cs` |
| Budgets read from `LatencyTriage` (100 us per DPC, 25 us per ISR); x64 structure sizes asserted in tests | `src/DpcTweaker.Core/Native/EtwDpcTracer.cs`, `tests/DpcTweaker.SelfTest/Program.cs` |

### Benchmark and planner (`5e7a452`)

- `CoreBenchmark` starts the kernel trace around a run when it can and keeps the QPC window of each
  core's best speed run and every 1 ms wake sample. Exact ISR/DPC overlap becomes `EtwStolenSpeedUs`;
  wake samples overlapped by an ISR or DPC are excluded (`ContaminatedWakeSamples`) unless that leaves
  fewer than five samples or less than 20% of them; sustained unmovable kernel time per core is stored
  as `UnmovableDpcUsPerSec`.
- `AdjustSpeedMs` subtracts the exact ETW overlap first, under the same 50% ceiling as before, and falls
  back to the `IsrPercent + DpcPercent` estimate when no ETW figure is present.
- `BenchResult` gains `EtwUsed` and `EtwNote`; a trace that fails or drops samples leaves the
  counter-based numbers untouched, and the stored summary appends `, ETW-cleaned` when `EtwUsed` is
  true. Legacy v2 results load with `EtwUsed` false and the ETW fields null; a future schema version is
  still rejected.
- `AffinityPlanner` scores speed through `AdjustSpeedMs` and adds a 0.15-weighted unmovable-load penalty
  when `EtwUsed` is true and a core carries `UnmovableDpcUsPerSec`; the core detail names sustained
  unmovable load above 10 us/s.

### Home trace card (`6be47d7`)

- A **Driver latency trace (ETW)** card on Home with **Start 30 s trace** and **Stop**. The capture is a
  fixed 30 s and runs only while started; no timer, startup hook or retry.
- Results table shows up to 15 drivers, worst max DPC first: Driver, Mobility, Max DPC, P99 DPC,
  Max ISR, Count, CPUs. A row is flagged when a single DPC or ISR exceeds the 100 us / 25 us budgets.
- A refused start, a bad `ProcessTrace` return or an empty trace is stated as a failed or empty trace,
  never as a clean result.

### Verification

```
dotnet build -c Release   ->  0 Warning(s), 0 Error(s)
--selftest                ->  1,734 passed, 0 failed
```

---

## Wave 17 — one catalogue row per device

`bad_drivers.json` listed the Pascal (`DEV_1B80`) and Ampere (`DEV_2204`) GPUs twice each, in rows sharing
a `driverFile` and a `hardwareIdPattern` with overlapping bugged versions. Nothing a user saw changed,
because the most severe match wins; what did change was the catalogue's own arithmetic, which depended on
which copy a reader counted, and two of its rules were duplicates of each other rather than coverage.

Each pair is now one row carrying the union of both: the combined bugged-version list (Pascal gained
`368.81`, which only the second copy listed), the higher `typicalLatencyUs`, the higher severity, the later
`recommendedVersion` (`471.11` for Ampere, which covers both the G-Sync and the ReBAR/ASPM paths), and both
descriptions of the mechanism. Version matching is untouched — whole-component comparison only.

The counts moved with the data: **77 → 75** catalogue rows, **55 → 53** PCI rules, 22 non-PCI rules
unchanged. `CC_0300` (three rows) and `VEN_10DE*` (two rows) still repeat deliberately: their bugged
versions are disjoint, so they describe separate defect eras of one device, not one device twice.

An assertion now fails on any re-introduced duplicate — a repeated driver, pattern and bugged version —
and two more pin the merged rows to the union of both halves. Verified by re-injecting the Pascal
duplicate: **5 assertions failed, exit 1**, and the suite went green again once it was removed.

```
--selftest  ->  1,873 passed, 0 failed
```

---

## Test growth

| Stage | Tests |
|---|---|
| Baseline | 215 |
| After Waves 1–2 | 276 |
| After Wave 4 | 316 |
| After Wave 5 | 371 |
| After Wave 6 | 393 |
| After DriftWatcher (cda74dc) | 450 |
| After Wave 8 | 570 |
| After Wave 9 (hybrid policy) | 600 |
| After Wave 10 (28-CPU matrix) | 828 |
| After Wave 11 (MPO removal) | 859 |
| After Wave 12 (latency triage) | **888** |
| After Wave 13 (post-1.0.0 fixes, built as 1.1.0; first released in 1.2.0) | 971 |
| After Wave 14 (catalogue, defaults, budgets, parking coupling, RSS alignment) | **1022** |
| After the 1.4.0 pass (Balanced path, preset scope, class-1 power, leftovers) | 1438 |
| After Wave 15 (v1.4.1-v1.4.2 + LPE hardening, CI source build, triage, and row-density filter) | **1,599** |
| After Wave 16 (kernel ETW tracer, benchmark/planner integration, Home trace card) | **1,734** |
| After Wave 17 (duplicate catalogue rows merged, one row per device) | **1,873** |

Every stage: `dotnet build -c Release` → **0 warnings, 0 errors**; `--selftest` → **0 failures**.

---

## Design notes

Constraints a maintainer needs before touching the parts below. These are properties of the
implementation, not defects waiting to be closed.

### `DpcTimerRes.exe` is a managed twin

`timerres.c` is the reference implementation. The shipped `DpcTimerRes.exe` is built with the in-box
`csc.exe` from managed code that P/Invokes `ntdll`, so it is functionally the same call path, 6.6 KB
instead of about 40 KB, and it depends on the .NET Framework 4.x that ships with Windows. Building the
C version requires a native toolchain that a stock Windows machine does not carry, which is why the
managed twin is shipped rather than the reference source compiled.

### RSS spans cannot be non-contiguous

NDIS receive-queue keywords describe a contiguous processor range, so the adapter's mask has to be the
range its queues cover (`Assignment.MaskCpus`) and `ChooseQueues` sizes the queue count to fill that
span. A pin from an earlier run is never widened to make the two agree: `AffinityPlanner.Clamp` narrows
the range instead, and when nothing fits no keywords are written and the row states why. Per-queue
verification would need `Get-NetAdapterRss` data that the Realtek driver does not populate.

### Coverage boundary

The self-test project referenced `DpcTweaker.Core` only until 1.4.0, when the `DpcTweaker.UI` view-model
project was added to it - they are plain `net10.0` with no WPF types, so rules such as "a preset tier applies
to one tab" became assertable in a console process. XAML is still outside it, so the assertion count remains
evidence about the engine and the view models and never about the window. Any interface change needs a
build plus a human look, and no number in this file changes that.

### One catalogue row per device

A row in `bad_drivers.json` is a device and a defect, so the same driver plus the same `hardwareIdPattern`
may appear more than once only when the bugged versions are disjoint — `CC_0300` covers three separate
NVIDIA defect eras that way, and `VEN_10DE*` covers two. Overlapping versions mean one device catalogued
twice, which is how Pascal `DEV_1B80` and Ampere `DEV_2204` sat in the file until Wave 17 merged them. A
duplicate was harmless at runtime (the most severe match wins) but not at the margin: it made the
catalogue's counts ambiguous and let the same device be described two different ways. The self-test now
fails on a repeated driver, pattern and version, so the ambiguity cannot come back silently.
