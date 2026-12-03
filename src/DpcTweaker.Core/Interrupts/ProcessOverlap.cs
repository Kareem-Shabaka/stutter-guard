using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace DpcTweaker.Core.Interrupts;

/// <summary>
/// One process whose processor affinity is restricted to a mask that names an interrupt core.
/// </summary>
/// <param name="Mask">The affinity mask Windows reports for the process, restricted (not every LP).</param>
/// <param name="OverlapCpus">The interrupt logical processors that mask includes.</param>
public sealed record OverlappingProcess(int Pid, string Name, ulong Mask, IReadOnlyList<int> OverlapCpus);

/// <summary>
/// A process whose affinity could not be read. The name is still known: ProcessName needs no handle,
/// so a user can be told <b>which</b> programs were unread rather than only how many. Without the names
/// the count is something to worry about; with them it is something to check off.
/// </summary>
/// <param name="Protected">True for the ones Windows shields from every user-mode caller, elevated or not.</param>
public sealed record UnreadableProcess(int Pid, string Name, bool Protected);

/// <summary>
/// Finds processes that are pinned onto the cores the interrupt plan reserves.
/// <para>
/// The scheduler has no interrupt-load heuristic: it does not know a core is servicing a device, so it
/// will happily run ordinary work there. Measured on the author's machine, a ready thread on an
/// interrupt core waited a median of 782 us against 8.9 us on a reserved one - roughly ninety times -
/// so a process restricted to those cores is competing with every interrupt the plan tried to isolate.
/// </para>
/// <para>
/// A <b>full</b> mask is not evidence of anything: it intersects every interrupt processor trivially
/// and restricts the process to nowhere. Only a restricted mask that happens to include an interrupt
/// core is a finding, which is why <see cref="IsRestricted"/> exists rather than an intersection test.
/// </para>
/// <para>
/// Read-only by design. Moving another process's affinity is runtime state that vanishes when the
/// process exits or the machine restarts, so there is nothing here a journal could make reversible;
/// the honest surface is to name the processes and who put them there.
/// </para>
/// </summary>
public static class ProcessOverlap
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr process, out UIntPtr processMask, out UIntPtr systemMask);

    /// <summary>
    /// The only access this scan needs: enough to query the process, and nothing that could change it.
    /// </summary>
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>Every logical processor of the group: the mask a process with no restriction reports.</summary>
    public static ulong FullMask(int logicalCount)
    {
        int n = Math.Clamp(logicalCount, 1, 64);
        return n >= 64 ? ulong.MaxValue : (1UL << n) - 1;
    }

    /// <summary>True when the mask names at least one processor but not all of them.</summary>
    public static bool IsRestricted(ulong mask, int logicalCount) =>
        mask != 0 && mask != FullMask(logicalCount);

    /// <summary>
    /// The pure test, so every branch is reachable without a process list.
    /// </summary>
    public static IReadOnlyList<OverlappingProcess> Find(
        IEnumerable<(int Pid, string Name, ulong Mask)> processes,
        IReadOnlyCollection<int> interruptCpus,
        int logicalCount)
    {
        if (interruptCpus is null || interruptCpus.Count == 0) return Array.Empty<OverlappingProcess>();

        var wanted = interruptCpus.Where(c => c >= 0 && c < 64).Distinct().OrderBy(c => c).ToArray();
        if (wanted.Length == 0) return Array.Empty<OverlappingProcess>();

        var found = new List<OverlappingProcess>();
        foreach (var (pid, name, mask) in processes)
        {
            if (!IsRestricted(mask, logicalCount)) continue;

            var hit = wanted.Where(c => (mask & (1UL << c)) != 0).ToArray();
            if (hit.Length == 0) continue;

            found.Add(new OverlappingProcess(pid, string.IsNullOrWhiteSpace(name) ? $"PID {pid}" : name, mask, hit));
        }

        return found.OrderBy(o => o.Pid).ToList();
    }

    /// <summary>
    /// The logical processors the devices' <b>current</b> interrupt pins name, exactly as pinned.
    /// <para>
    /// Not the plan's <c>DeviceCpus</c>: that is where devices would go, and on a tuned machine the two
    /// differ. Using the plan reported 104 overlaps on the author's own machine, whose live pins sit on
    /// the even processors while its Process Lasso catch-all sits on the odd ones.
    /// </para>
    /// <para>
    /// Deliberately <b>not</b> expanded to SMT siblings, although a device's DPCs may run on any thread
    /// of its core. The project measured sibling occupancy and rejected whole-core isolation on the
    /// result (P8: sibling-shared p99 19 us against 465 us isolated), so a process on a sibling is not a
    /// finding. Expanding here reported the same 104 processes a second time for a cost that was
    /// measured not to exist.
    /// </para>
    /// </summary>
    public static IReadOnlyList<int> LiveCpus(IEnumerable<DpcTweaker.Core.Detection.PciDevice> devices)
    {
        var cpus = new HashSet<int>();
        foreach (var d in devices)
        {
            if (d.ExistingMask is not ulong mask || mask == 0) continue;
            for (int c = 0; c < 64; c++)
                if ((mask & (1UL << c)) != 0) cpus.Add(c);
        }
        return cpus.OrderBy(c => c).ToList();
    }
    /// <summary>
    /// Reads the live process list. <paramref name="unreadable"/> counts the processes whose affinity
    /// could not be read - protected and other-user processes answer ACCESS_DENIED without elevation,
    /// and a silent zero would look like a clean machine.
    /// </summary>
    /// <summary>Idle and System are kernel pseudo-processes: no user-mode tool can read their affinity.</summary>
    private static readonly int[] NeverReadable = { 0, 4 };

    /// <summary>
    /// Kernel anti-cheat clients. Their driver guards the user-mode service: a query handle can be
    /// refused, can stall the game for a moment, and is exactly the shape a protection is built to
    /// treat as tampering. Nothing about this scan needs those answers, so they are reported instead of
    /// opened - counted with the processes Windows already shields, which is what they are from user
    /// mode's point of view. Names are ProcessName (no ".exe"), compared case-insensitively.
    /// </summary>
    private static readonly HashSet<string> SkippedAntiCheatProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "vgc", "vgtray",                       // Riot Vanguard
        "EasyAntiCheat", "EasyAntiCheat_EOS",  // Epic / Easy Anti-Cheat
        "BEService", "BEDaisy",                // BattlEye
        "FACEITService", "faceitclient",       // FACEIT AC
        "PnkBstrA", "PnkBstrB",                // PunkBuster
        "xhunter1",                            // XignCode3
        "HoYoKProtect", "mhyprot2",            // HoYoverse / Genshin
        "SGuard64", "SGuardSvc64",             // Tencent ACE (Delta Force, etc.)
        "ACE-Tray",
    };

    /// <summary>True when this process name belongs to a kernel anti-cheat client.</summary>
    public static bool IsAntiCheatProcess(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^4];
        return SkippedAntiCheatProcesses.Contains(trimmed);
    }

    /// <summary>True when this process is running with administrative rights.</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads one process's affinity mask through a handle opened for exactly that.
    /// <para>
    /// Deliberately not <see cref="Process.Handle"/>: in this runtime that asks for PROCESS_ALL_ACCESS,
    /// so a read-only report requested the right to write to, and to create a thread in, every process
    /// it listed - and was then refused on other-account processes it could have read. The scan needs
    /// PROCESS_QUERY_LIMITED_INFORMATION and nothing more, which Windows grants far more freely.
    /// </para>
    /// </summary>
    /// <returns>False when the handle or the mask cannot be obtained: a refusal, not a fault.</returns>
    public static bool TryReadAffinity(int pid, out ulong mask)
    {
        mask = 0;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessAffinityMask(h, out UIntPtr processMask, out _)) return false;
            mask = (ulong)processMask;
            return true;
        }
        finally
        {
            // Every path out of here - read, refusal, or an exception - closes the handle.
            CloseHandle(h);
        }
    }

    public static IReadOnlyList<OverlappingProcess> Sample(
        IReadOnlyCollection<int> interruptCpus, int logicalCount, out int unreadable) =>
        Sample(interruptCpus, logicalCount, out unreadable, out _);

    /// <param name="protectedCount">
    /// How many of <paramref name="unreadable"/> are Windows processes that no user-mode tool can read,
    /// elevated or not - System, Idle and the protected-light ones. Telling an already-elevated user to
    /// "run as administrator" was advice they had already followed: the app is manifest-elevated, and the
    /// count they saw was entirely these. Measured on the author's machine, elevation dropped the total
    /// from 87 to 15, and every one of the 15 was in this category.
    /// </param>
    public static IReadOnlyList<OverlappingProcess> Sample(
        IReadOnlyCollection<int> interruptCpus, int logicalCount, out int unreadable, out int protectedCount) =>
        Sample(interruptCpus, logicalCount, out unreadable, out protectedCount, out _);

    public static IReadOnlyList<OverlappingProcess> Sample(
        IReadOnlyCollection<int> interruptCpus, int logicalCount,
        out int unreadable, out int protectedCount, out IReadOnlyList<UnreadableProcess> unreadableNames)
    {
        unreadable = 0;
        protectedCount = 0;
        unreadableNames = Array.Empty<UnreadableProcess>();
        var rows = new List<(int, string, ulong)>();
        var blind = new List<UnreadableProcess>();

        // GetProcessAffinityMask answers for one processor group, so masks are only meaningful up to
        // 64 logical processors. Beyond that the count is reported instead of a false negative.
        if (logicalCount > 64)
        {
            unreadable = -1;
            return Array.Empty<OverlappingProcess>();
        }

        // Taken once so disposal is deterministic. These Process objects are backed by process info and
        // open no OS handle until one is asked for, so the only handle this scan owns is the one
        // TryReadAffinity opens and closes per process. The outer finally disposes every object in the
        // snapshot even when the loop leaves early; it is not a handle leak that it prevents but
        // undisposed snapshot entries, each of which may still be holding a handle ProcessName opened.
        var procs = Process.GetProcesses();
        try
        {
            foreach (var p in procs)
            {
                try
                {
                    string name = SafeName(p);

                    // Before any handle exists: a kernel anti-cheat client is counted, never opened.
                    // Protected is true because the refusal is the protection's design, not a missing
                    // privilege the user could grant by running as administrator.
                    if (IsAntiCheatProcess(name))
                    {
                        protectedCount++;
                        unreadable++;
                        blind.Add(new UnreadableProcess(p.Id, name, Protected: true));
                        continue;
                    }

                    // Least privilege: OpenProcess with query-only rights, not Process.Handle, which
                    // asks for PROCESS_ALL_ACCESS on every process in the list.
                    if (!TryReadAffinity(p.Id, out ulong mask))
                    {
                        // Idle and System, plus everything Windows protects from user mode (System-owned
                        // services running protected, audiodg, Defender's components). Elevation does not
                        // change these, so they are counted apart from the ones a refusal actually explains.
                        bool shielded = IsShielded(p);
                        if (shielded) protectedCount++;
                        unreadable++;
                        blind.Add(new UnreadableProcess(p.Id, name, shielded));
                        continue;
                    }
                    rows.Add((p.Id, name, mask));
                }
                catch
                {
                    bool shielded = IsShielded(p);
                    if (shielded) protectedCount++;
                    unreadable++;
                    blind.Add(new UnreadableProcess(p.Id, SafeName(p), shielded));
                }
                finally
                {
                    // Released per iteration, so the scan never holds more than one at a time.
                    p.Dispose();
                }
            }
        }
        finally
        {
            // Dispose is idempotent, so this only does work for entries the loop never reached.
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
        }

        // Busiest-looking first is not knowable here, so order by name for a stable, scannable list.
        unreadableNames = blind.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                               .ThenBy(b => b.Pid)
                               .ToList();
        return Find(rows, interruptCpus, logicalCount);
    }

    /// <summary>ProcessName can throw on a protected process; the name is the whole point, so guard it.</summary>
    private static string SafeName(Process p)
    {
        try { return p.ProcessName; } catch { return "pid " + p.Id; }
    }

    /// <summary>
    /// True when Windows shields this process from user mode: Idle and System always, and the
    /// protected-light processes that live in session 0.
    /// <para>
    /// SessionId opens its own handle, so it throws on a process that exited between the snapshot and
    /// this call. Answering "not shielded" there is what stops a dying process from turning one report
    /// entry into an exception - and it matters most from inside a catch block, where a throw is not
    /// caught by that block and would abort the whole scan.
    /// </para>
    /// </summary>
    private static bool IsShielded(Process p)
    {
        if (NeverReadable.Contains(p.Id)) return true;
        try { return p.SessionId == 0; }
        catch { return false; }
    }
}