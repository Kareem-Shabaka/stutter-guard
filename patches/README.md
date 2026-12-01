# Stutter Guard fork patches

Base: `upstream/main` at `c3ca99f530c0fe2120e4bfc2492cdbe8f2d4ca0a`. The source branch in this fork is `windows-legacy`; `main` stays on the upstream baseline.

Apply in order:

| Patch | Contents |
| --- | --- |
| `0001-legacy-dotnet6.patch` | Port the WPF app to a self-contained .NET 6 x64 build: classic controls, OS manifest, older PowerShell/WMI support, and build/test tooling. |
| `0002-legacy-tweaks.patch` | Select a compatible power plan and check individual settings before writing; gate Fast Startup, RSS, MSI, NIC, AMD GPU, service-default and boot tweaks on Windows and device capabilities. Modern paths stay available where supported. |

To reproduce the source in an existing clone of the fork (Git Bash, from the root):

```bash
repo="$PWD"
git worktree add --detach ../stutter-guard-patch-replay c3ca99f530c0fe2120e4bfc2492cdbe8f2d4ca0a
git -C ../stutter-guard-patch-replay am "$repo"/patches/[0-9][0-9][0-9][0-9]-*.patch
git -C ../stutter-guard-patch-replay diff --exit-code HEAD windows-legacy -- . ':!.gitattributes' ':!patches'
```

Do not apply the patches to `windows-legacy` itself: the changes are already in its history. When adding a source change, export the source commit with `git format-patch -1 --no-signature --start-number <next-number> -o patches`, and update the table. Keep the archive/documentation commit out of the series.

Verification for this series: Release build, 1,538 self-test checks, 27 temporary HKCU registry round-trip checks and standalone EXE read-only scan on Windows Embedded 8.1 Industry Enterprise x64 (build 9600). Windows 7 SP1, 8.0 and 10/11 were tested with simulated profiles, not separately booted for this release. Windows 8.0 is experimental. No live system tweaks were applied.