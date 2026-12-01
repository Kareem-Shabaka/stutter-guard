# Stutter Guard Legacy

- Develop the x64 Windows 7 SP1 / 8 / 8.1 port in `FeraVolt/stutter-guard:windows-legacy`. Keep `main` as the upstream base and record fork changes in `patches/`.
- Use .NET SDK 6.0.428 (`global.json`); the compiler is a build-only dependency. Keep WPF and a self-contained `publish\StutterGuard.exe`.
- Keep scans read-only, system changes journalled, and rollback usable without this executable. Do not exercise live tweaks on a user's machine without permission.
- Check with `dotnet build StutterGuard.sln -c Release`, `dotnet run --project tests/DpcTweaker.SelfTest -c Release`, and `build.cmd`. Verify the single published EXE on target Windows separately.