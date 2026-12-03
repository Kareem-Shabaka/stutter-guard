# Stutter Guard fork patches

For `1.4.3-legacy.1`, apply `legacy-1.4.3.patch` with `git apply --index` on `upstream/main` at `396a1454ee5b556245a86b70ad9f63c78ac2f414` (upstream `v1.4.3`). This patch contains the complete legacy source diff for that base. The source branch is `windows-legacy`.

To verify in a disposable worktree (Git Bash, from the root):

```bash
repo="$PWD"
git worktree add --detach ../stutter-guard-patch-replay 396a1454ee5b556245a86b70ad9f63c78ac2f414
git -C ../stutter-guard-patch-replay apply --index "$repo/patches/legacy-1.4.3.patch"
git -C ../stutter-guard-patch-replay diff --cached --exit-code 1.4.3-legacy.1 -- . ':!.gitattributes' ':!patches'
git worktree remove --force ../stutter-guard-patch-replay
```

## Historical series: `1.4.2-legacy.2`

Base: `upstream/main` at `c3ca99f530c0fe2120e4bfc2492cdbe8f2d4ca0a`.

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
git -C ../stutter-guard-patch-replay diff --exit-code HEAD 1.4.2-legacy.2 -- . ':!.gitattributes' ':!patches'
git worktree remove ../stutter-guard-patch-replay
```

Do not apply either patch set to `windows-legacy` itself: the changes are already in its history.

Verification for this series: Release build, 1,538 self-test checks, 27 temporary HKCU registry round-trip checks and standalone EXE read-only scan on Windows Embedded 8.1 Industry Enterprise x64 (build 9600). Windows 7 SP1, 8.0 and 10/11 were tested with simulated profiles, not separately booted for this release. Windows 8.0 is experimental. No live system tweaks were applied.