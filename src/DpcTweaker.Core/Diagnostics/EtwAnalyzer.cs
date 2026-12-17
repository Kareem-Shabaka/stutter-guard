using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace DpcTweaker.Core.Diagnostics;

/// <summary>
/// Which kernel PerfInfo event a sample came from. Dpc, TimerDpc and ThreadDpc are the same thing to
/// this code - DPC execution - and differ only in the label the kernel attached to it, so a DPC count
/// here covers all three.
/// </summary>
public enum EtwEventKind { Isr, Dpc, TimerDpc, ThreadDpc }

/// <summary>
/// One kernel ISR or DPC execution: which CPU, when it started and ended, and the driver routine that
/// ran.
/// <para>
/// Both timestamps are raw performance-counter ticks, never FILETIME. The trace session is started with
/// PROCESS_TRACE_MODE_RAW_TIMESTAMP precisely so the payload's InitialTime and the event header's
/// TimeStamp share one clock, and that clock is the same QPC that <see cref="Stopwatch.GetTimestamp"/>
/// reads - which is what makes <see cref="EtwAnalyzer.OverlapSummary"/> able to intersect kernel work
/// with a benchmark window measured in this process.
/// </para>
/// </summary>
public readonly record struct EtwSample(EtwEventKind Kind, int Cpu, long StartQpc, long EndQpc, ulong Routine)
{
    /// <summary>True for everything that is not an interrupt service routine.</summary>
    public bool IsDpc => Kind != EtwEventKind.Isr;
}

/// <summary>
/// A loaded kernel module as RTL_PROCESS_MODULES reports it: the address range a routine pointer can
/// fall in, and the file name to attribute it to.
/// </summary>
public readonly record struct KernelModule(ulong BaseAddress, uint ImageSize, string Name);

/// <summary>
/// Whether a driver's device can be moved to another core at all.
/// <para>
/// This is the honest boundary of the whole app: an interrupt can be steered, a driver's own execution
/// time cannot. Classifying a driver as Unmovable is what stops a summary implying that a pin would
/// have helped.
/// </para>
/// </summary>
public enum DriverMobility { Movable, Unmovable, Unknown }

/// <summary>One driver's totals across a trace, with the budgets attached.</summary>
public sealed record DriverEtwStats(
    string Name,
    DriverMobility Mobility,
    int IsrCount,
    int DpcCount,
    double MaxIsrUs,
    double MaxDpcUs,
    double P99DpcUs,
    double MeanDpcUs,
    double TotalUs,
    IReadOnlyList<int> CpusSeen);

/// <summary>One CPU's totals across a trace.</summary>
/// <param name="UnmovableUsPerSec">
/// Time spent in drivers this app cannot move, per second of the trace. The figure that tells a user
/// whether a core is losing time to something a pin cannot fix.
/// </param>
public sealed record CpuEtwStats(
    int Cpu,
    int IsrCount,
    int DpcCount,
    double TotalUs,
    double UnmovableUs,
    double UnmovableUsPerSec,
    double MaxEventUs);

/// <summary>The result of one trace, per driver and per CPU.</summary>
public sealed class EtwTraceSummary
{
    /// <summary>No samples: an empty trace, or one that could not be analysed at all.</summary>
    public static EtwTraceSummary Empty { get; } = new(
        Array.Empty<DriverEtwStats>(), Array.Empty<CpuEtwStats>(), 0, 0);

    public EtwTraceSummary(IReadOnlyList<DriverEtwStats> drivers, IReadOnlyList<CpuEtwStats> cpus,
        int sampleCount, double elapsedSeconds)
    {
        Drivers = drivers;
        Cpus = cpus;
        SampleCount = sampleCount;
        ElapsedSeconds = elapsedSeconds;
    }

    /// <summary>Per driver, worst total time first.</summary>
    public IReadOnlyList<DriverEtwStats> Drivers { get; }

    /// <summary>Per CPU, ascending.</summary>
    public IReadOnlyList<CpuEtwStats> Cpus { get; }

    /// <summary>How many samples the summary was built from.</summary>
    public int SampleCount { get; }

    /// <summary>Length of the trace window in seconds, as the caller measured it.</summary>
    public double ElapsedSeconds { get; }
}

/// <summary>
/// Turns kernel ETW samples into the numbers the app reports, and nothing else: no P/Invoke, no clock,
/// no ambient state. Every entry point is a pure function of its arguments, so every branch is testable
/// without an elevated trace session - which is the only kind of session that can produce real input.
/// <para>
/// The payload layouts here are the ones PerfInfo writes on x64, and the rejections matter as much as
/// the parses: a malformed event must produce no sample rather than a plausible-looking zero, because a
/// zero reads as "this driver is fine" and that is exactly the claim this data exists to support.
/// </para>
/// </summary>
public static class EtwAnalyzer
{
    /// <summary>
    /// Size of one RTL_PROCESS_MODULE_INFORMATION entry on x64. Asserted rather than assumed:
    /// ImageBase @16, ImageSize @24, OffsetToFileName @38, FullPathName[256] @40.
    /// </summary>
    public const int ModuleInformationSize = 296;

    /// <summary>
    /// No single ISR or DPC runs for a minute. A delta longer than this is a clock or layout fault, not
    /// a measurement, so it is refused instead of reported as the worst event on the machine.
    /// </summary>
    public const double MaxEventSeconds = 60.0;

    private static readonly HashSet<string> Movable = new(StringComparer.OrdinalIgnoreCase)
    {
        // Graphics: the device can be moved, the per-frame work cannot.
        "amdkmdag.sys", "nvlddmkm.sys", "igdkmd64.sys", "igdkmdn64.sys", "igdkmdnd64.sys",
        // Network.
        "rt640x64.sys", "rt25cx21x64.sys", "rt25cx22x64.sys", "e1d68x64.sys", "e2f68.sys", "e2fn.sys",
        "ndis.sys", "NetAdapterCx.sys",
        // USB.
        "USBXHCI.SYS", "ucx01000.sys", "usbhub3.sys",
        // Audio.
        "HDAudBus.sys", "HdAudio.sys", "RTKVHD64.sys", "RTKUSBA64.sys", "usbaudio.sys", "usbaudio2.sys",
        "portcls.sys",
    };

    private static readonly HashSet<string> Unmovable = new(StringComparer.OrdinalIgnoreCase)
    {
        // Storage: never moved, by this app's own rule and by the risk of a wrong pin.
        "stornvme.sys", "storport.sys", "storahci.sys", "iaStorVD.sys", "nvraid.sys", "nvstor.sys",
        // Firmware and kernel: no device to move, or a core that must stay where it is.
        "ACPI.sys", "ntoskrnl.exe", "hal.dll", "dxgkrnl.sys", "Wdf01000.sys", "pci.sys", "tcpip.sys",
    };

    /// <summary>
    /// Parses one PerfInfo payload into a sample.
    /// <para>
    /// Uses <see cref="Stopwatch.Frequency"/> as the tick rate. That is not an assumption: the session is
    /// started with Wnode.ClientContext = 1, so the kernel timestamps these events with the same
    /// performance counter <see cref="Stopwatch.GetTimestamp"/> reads, and
    /// <see cref="Stopwatch.Frequency"/> is that counter's rate. Callers that know the rate (the tracer
    /// does) should use the overload that takes it.
    /// </para>
    /// </summary>
    public static bool TryParsePerfInfoPayload(byte opcode, ReadOnlySpan<byte> payload, int cpu,
        long endQpc, out EtwSample sample) =>
        TryParsePerfInfoPayload(opcode, payload, cpu, endQpc, Stopwatch.Frequency, out sample);

    /// <summary>
    /// Parses one PerfInfo payload into a sample, or returns false for anything that is not a well-formed
    /// ISR/DPC event. Rejected: an unknown opcode, a payload shorter than the event's own header, a
    /// negative CPU, an end before the start, an end far in the future, and a tick rate that cannot
    /// validate any of it.
    /// </summary>
    /// <param name="opcode">EventDescriptor.Opcode: 66 ThreadDPC, 67 ISR, 68 DPC, 69 TimerDPC.</param>
    /// <param name="payload">The event's user data, starting at InitialTime.</param>
    /// <param name="cpu">ETW_BUFFER_CONTEXT.ProcessorNumber, the CPU the event ran on.</param>
    /// <param name="endQpc">EventHeader.TimeStamp, raw QPC ticks.</param>
    /// <param name="qpcFrequency">Ticks per second of the QPC the kernel stamped the event with.</param>
    public static bool TryParsePerfInfoPayload(byte opcode, ReadOnlySpan<byte> payload, int cpu,
        long endQpc, long qpcFrequency, out EtwSample sample)
    {
        sample = default;
        if (cpu < 0 || qpcFrequency <= 0) return false;

        EtwEventKind kind;
        int required;
        switch (opcode)
        {
            case 66: kind = EtwEventKind.ThreadDpc; required = 16; break;
            case 67: kind = EtwEventKind.Isr; required = 20; break;
            case 68: kind = EtwEventKind.Dpc; required = 16; break;
            case 69: kind = EtwEventKind.TimerDpc; required = 16; break;
            default: return false;
        }

        if (payload.Length < required) return false;

        long initialTime = BinaryPrimitives.ReadInt64LittleEndian(payload);
        ulong routine = BinaryPrimitives.ReadUInt64LittleEndian(payload[8..]);

        if (endQpc < initialTime) return false;

        // Unchecked subtraction, then a sign check: with InitialTime at long.MinValue the difference
        // overflows to a negative and a plain "> max" test would accept it.
        long ticks = unchecked(endQpc - initialTime);
        if (ticks < 0) return false;
        if (ticks > MaxEventSeconds * qpcFrequency) return false;

        sample = new EtwSample(kind, cpu, initialTime, endQpc, routine);
        return true;
    }

    /// <summary>
    /// Microseconds between two QPC readings. Zero for a non-positive rate or a window that is not
    /// positive, so a broken clock produces nothing rather than a negative duration.
    /// </summary>
    public static double DurationUs(long startQpc, long endQpc, long qpcFrequency)
    {
        if (qpcFrequency <= 0 || endQpc <= startQpc) return 0;
        return (endQpc - startQpc) * 1_000_000.0 / qpcFrequency;
    }

    /// <summary>
    /// Names the driver a routine pointer belongs to, by binary search over modules sorted by base
    /// address. "unknown" when the pointer is outside every module, or when there is no module list -
    /// which is the honest answer, because the alternative is guessing a driver the machine never named.
    /// </summary>
    public static string ResolveDriver(ulong routine, IReadOnlyList<KernelModule> sortedModules)
    {
        if (routine == 0 || sortedModules is null || sortedModules.Count == 0) return "unknown";

        // Last module whose base is at or below the pointer.
        int low = 0, high = sortedModules.Count - 1, found = -1;
        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            if (sortedModules[mid].BaseAddress <= routine)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0) return "unknown";
        KernelModule module = sortedModules[found];
        if (module.ImageSize == 0) return "unknown";
        // Subtraction first: base <= routine here, so this cannot wrap, and a pointer at Base + Size
        // falls through to the next module instead of being counted as the previous one's last byte.
        return routine - module.BaseAddress < module.ImageSize ? module.Name : "unknown";
    }

    /// <summary>
    /// Whether the device behind a driver can be moved to another core. Case-insensitive, accepts a full
    /// path and keeps only the file name. Null, empty and unrecognised names are Unknown rather than a
    /// guess in either direction.
    /// </summary>
    public static DriverMobility ClassifyDriver(string? driverName)
    {
        if (string.IsNullOrWhiteSpace(driverName)) return DriverMobility.Unknown;

        int cut = driverName.LastIndexOfAny(['\\', '/']);
        string name = cut >= 0 ? driverName[(cut + 1)..] : driverName;
        if (name.Length == 0) return DriverMobility.Unknown;

        if (Movable.Contains(name)) return DriverMobility.Movable;
        if (Unmovable.Contains(name)) return DriverMobility.Unmovable;
        return DriverMobility.Unknown;
    }

    /// <summary>
    /// Aggregates samples into per-driver and per-CPU totals.
    /// <para>
    /// P99 is nearest-rank over the DPC durations of that driver: the smallest value whose rank covers
    /// 99% of them, so 100 samples give the 99th and one sample gives itself. Elapsed time of zero (or
    /// anything that is not a finite non-negative number) yields no rate rather than a division by zero.
    /// A tick rate that cannot produce durations yields an empty summary: counts without durations would
    /// read as a quiet machine.
    /// </para>
    /// </summary>
    public static EtwTraceSummary Summarize(IEnumerable<EtwSample> samples,
        IReadOnlyList<KernelModule> sortedModules, long qpcFrequency, double elapsedSeconds)
    {
        if (samples is null || qpcFrequency <= 0) return EtwTraceSummary.Empty;
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds < 0) elapsedSeconds = 0;

        var drivers = new Dictionary<string, DriverAcc>(StringComparer.OrdinalIgnoreCase);
        var cpus = new Dictionary<int, CpuAcc>();
        int count = 0;

        foreach (EtwSample sample in samples)
        {
            if (sample.EndQpc < sample.StartQpc) continue;

            double us = DurationUs(sample.StartQpc, sample.EndQpc, qpcFrequency);
            string name = ResolveDriver(sample.Routine, sortedModules);
            DriverMobility mobility = ClassifyDriver(name);

            if (!drivers.TryGetValue(name, out DriverAcc? driver))
            {
                driver = new DriverAcc(name, mobility);
                drivers[name] = driver;
            }
            driver.Add(sample, us);

            if (!cpus.TryGetValue(sample.Cpu, out CpuAcc? cpu))
            {
                cpu = new CpuAcc(sample.Cpu);
                cpus[sample.Cpu] = cpu;
            }
            cpu.Add(sample, us, mobility == DriverMobility.Unmovable);

            count++;
        }

        List<DriverEtwStats> driverStats = drivers.Values
            .Select(d => d.ToStats())
            .OrderByDescending(d => d.TotalUs)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ToList();

        List<CpuEtwStats> cpuStats = cpus.Values
            .Select(c => c.ToStats(elapsedSeconds))
            .OrderBy(c => c.Cpu)
            .ToList();

        return new EtwTraceSummary(driverStats, cpuStats, count, elapsedSeconds);
    }

    /// <summary>
    /// How much of a benchmark window one CPU spent inside kernel ISR/DPC work, and whether anything at
    /// all crossed it.
    /// <para>
    /// This is exact interval intersection, not a sum of events that happen to start inside the window: a
    /// DPC that began before the window and ended inside it contributes only the part that overlaps, so a
    /// benchmark can subtract kernel time from its own measurements without double counting or crediting
    /// work that finished first. HadExternalEvent is the question a caller cannot answer from the total
    /// alone: it is true only for an event that shares a non-zero span with the window, so an event that
    /// merely touches the window at its edge is excluded from both the microseconds and the flag.
    /// Overlapping samples on the same CPU are merged, so a tick of window time stolen by nested ISR
    /// and DPC work is counted once.
    /// </para>
    /// </summary>
    public static (double TotalOverlapUs, bool HadExternalEvent) OverlapSummary(
        IReadOnlyList<EtwSample> cpuSamples, long windowStartQpc, long windowEndQpc, long qpcFrequency)
    {
        if (cpuSamples is null || cpuSamples.Count == 0) return (0, false);
        if (qpcFrequency <= 0 || windowEndQpc <= windowStartQpc) return (0, false);

        // Clip each sample to the window, then merge overlaps so nested ISR/DPC work cannot be
        // counted twice. Each tick of window time is attributed at most once.
        var clipped = new List<(long Start, long End)>(cpuSamples.Count);
        foreach (EtwSample sample in cpuSamples)
        {
            long start = Math.Max(sample.StartQpc, windowStartQpc);
            long end = Math.Min(sample.EndQpc, windowEndQpc);
            if (end <= start) continue;
            clipped.Add((start, end));
        }
        if (clipped.Count == 0) return (0, false);

        clipped.Sort((a, b) => a.Start.CompareTo(b.Start));
        long ticks = 0;
        long curStart = clipped[0].Start;
        long curEnd = clipped[0].End;
        for (int i = 1; i < clipped.Count; i++)
        {
            (long start, long end) = clipped[i];
            if (start <= curEnd)
            {
                if (end > curEnd) curEnd = end;
            }
            else
            {
                ticks += curEnd - curStart;
                curStart = start;
                curEnd = end;
            }
        }
        ticks += curEnd - curStart;

        return (ticks * 1_000_000.0 / qpcFrequency, true);
    }

    /// <summary>
    /// Reads RTL_PROCESS_MODULES (SystemModuleInformation, class 11) into a list sorted by base address,
    /// ready for <see cref="ResolveDriver"/>. Only file names are kept, taken from OffsetToFileName, so
    /// attribution and <see cref="ClassifyDriver"/> see the same string.
    /// <para>
    /// Zero-base and zero-size entries are dropped: they can never contain a routine pointer, and leaving
    /// them in would put an unmatchable range at the head of a sorted list. A buffer that is too short for
    /// its declared count yields what it actually holds, never a read past the end.
    /// </para>
    /// </summary>
    public static IReadOnlyList<KernelModule> ParseSystemModules(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 8 + ModuleInformationSize) return Array.Empty<KernelModule>();

        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        int available = (buffer.Length - 8) / ModuleInformationSize;
        int count = declared < (uint)available ? (int)declared : available;

        var modules = new List<KernelModule>(count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = buffer.Slice(8 + i * ModuleInformationSize, ModuleInformationSize);
            ulong baseAddress = BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]);
            uint imageSize = BinaryPrimitives.ReadUInt32LittleEndian(entry[24..]);
            ushort nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(entry[38..]);
            if (baseAddress == 0 || imageSize == 0) continue;

            ReadOnlySpan<byte> path = entry.Slice(40, 256);
            int length = path.IndexOf((byte)0);
            if (length < 0) length = path.Length;
            string full = Encoding.ASCII.GetString(path[..length]);

            string name = full;
            if (nameOffset > 40 && nameOffset - 40 < length)
            {
                name = full[(nameOffset - 40)..];
            }
            else
            {
                int cut = full.LastIndexOfAny(['\\', '/']);
                if (cut >= 0 && cut + 1 < full.Length) name = full[(cut + 1)..];
            }

            modules.Add(new KernelModule(baseAddress, imageSize, name.Length > 0 ? name : "unknown"));
        }

        modules.Sort((a, b) => a.BaseAddress.CompareTo(b.BaseAddress));
        return modules;
    }

    /// <summary>Running totals for one driver.</summary>
    private sealed class DriverAcc
    {
        private readonly List<double> _dpcUs = [];
        private readonly HashSet<int> _cpus = [];
        private double _sumDpcUs;

        public DriverAcc(string name, DriverMobility mobility)
        {
            Name = name;
            Mobility = mobility;
        }

        private string Name { get; }
        private DriverMobility Mobility { get; }
        private int IsrCount { get; set; }
        private int DpcCount { get; set; }
        private double MaxIsrUs { get; set; }
        private double MaxDpcUs { get; set; }
        private double TotalUs { get; set; }

        public void Add(EtwSample sample, double us)
        {
            _cpus.Add(sample.Cpu);
            TotalUs += us;
            if (sample.IsDpc)
            {
                DpcCount++;
                _sumDpcUs += us;
                _dpcUs.Add(us);
                if (us > MaxDpcUs) MaxDpcUs = us;
            }
            else
            {
                IsrCount++;
                if (us > MaxIsrUs) MaxIsrUs = us;
            }
        }

        public DriverEtwStats ToStats()
        {
            double p99 = 0;
            if (_dpcUs.Count > 0)
            {
                _dpcUs.Sort();
                int rank = (int)Math.Ceiling(0.99 * _dpcUs.Count);
                p99 = _dpcUs[Math.Max(0, rank - 1)];
            }

            return new DriverEtwStats(Name, Mobility, IsrCount, DpcCount, MaxIsrUs, MaxDpcUs, p99,
                DpcCount > 0 ? _sumDpcUs / DpcCount : 0, TotalUs, _cpus.OrderBy(c => c).ToList());
        }
    }

    /// <summary>Running totals for one CPU.</summary>
    private sealed class CpuAcc(int cpu)
    {
        private int Cpu { get; } = cpu;
        private int IsrCount { get; set; }
        private int DpcCount { get; set; }
        private double TotalUs { get; set; }
        private double UnmovableUs { get; set; }
        private double MaxEventUs { get; set; }

        public void Add(EtwSample sample, double us, bool unmovable)
        {
            if (sample.IsDpc) DpcCount++; else IsrCount++;
            TotalUs += us;
            if (unmovable) UnmovableUs += us;
            if (us > MaxEventUs) MaxEventUs = us;
        }

        public CpuEtwStats ToStats(double elapsedSeconds) =>
            new(Cpu, IsrCount, DpcCount, TotalUs, UnmovableUs,
                elapsedSeconds > 0 && double.IsFinite(elapsedSeconds) ? UnmovableUs / elapsedSeconds : 0,
                MaxEventUs);
    }
}
