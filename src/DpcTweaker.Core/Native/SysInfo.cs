using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DpcTweaker.Core.Native;

/// <summary>
/// One CPU set from GetSystemCpuSetInformation. SchedulingClass is Windows' preferred-core
/// ranking (higher = the scheduler prefers it; AMD CPPC / Intel Turbo Boost Max ranks end up here).
/// </summary>
public sealed record CpuSetEntry(int LogicalIndex, int Group, int CoreIndex, int LastLevelCacheIndex,
    int EfficiencyClass, int SchedulingClass, bool Parked);

/// <summary>Per-CPU counters since boot (NtQuerySystemInformation).</summary>
public sealed record CpuCounters(long IdleTime, long KernelTime, long UserTime, long DpcTime, long InterruptTime,
    uint InterruptCount, uint DpcCount);

public static class SysInfo
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemCpuSetInformation(IntPtr information, uint bufferLength, out uint returnedLength,
        IntPtr process, uint flags);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

    private const int SystemProcessorPerformanceInformation = 8;
    private const int SystemInterruptInformation = 23;

    public static IReadOnlyList<CpuSetEntry> CpuSets()
    {
        try
        {
            GetSystemCpuSetInformation(IntPtr.Zero, 0, out uint len, IntPtr.Zero, 0);
            if (len == 0) return Array.Empty<CpuSetEntry>();
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetSystemCpuSetInformation(buf, len, out len, IntPtr.Zero, 0)) return Array.Empty<CpuSetEntry>();
                var bytes = new byte[len];
                Marshal.Copy(buf, bytes, 0, (int)len);
                return ParseCpuSets(bytes);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return Array.Empty<CpuSetEntry>();
        }
    }

    /// <summary>
    /// SYSTEM_CPU_SET_INFORMATION: DWORD Size, DWORD Type, then CpuSet:
    ///   DWORD Id @8, WORD Group @12, BYTE LogicalProcessorIndex @14, BYTE CoreIndex @15,
    ///   BYTE LastLevelCacheIndex @16, BYTE NumaNodeIndex @17, BYTE EfficiencyClass @18,
    ///   BYTE AllFlags @19 (bit 0 = Parked), BYTE SchedulingClass @20 (union with Reserved), DWORD64 AllocationTag @24.
    /// </summary>
    public static IReadOnlyList<CpuSetEntry> ParseCpuSets(ReadOnlySpan<byte> buf)
    {
        var list = new List<CpuSetEntry>();
        int off = 0;
        while (off + 8 <= buf.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(buf[off..]);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(buf[(off + 4)..]);
            if (size < 24 || off + size > buf.Length) break;
            if (type == 0) // CpuSetInformation
            {
                var e = buf.Slice(off, (int)size);
                list.Add(new CpuSetEntry(
                    LogicalIndex: e[14],
                    Group: BinaryPrimitives.ReadUInt16LittleEndian(e[12..]),
                    CoreIndex: e[15],
                    LastLevelCacheIndex: e[16],
                    EfficiencyClass: e[18],
                    SchedulingClass: e[20],
                    Parked: (e[19] & 1) != 0));
            }
            off += (int)size;
        }
        return list;
    }

    /// <summary>Counters for every logical CPU in processor group 0, indexed by CPU number.</summary>
    public static CpuCounters[] Counters(int cpuCount)
    {
        const int perfSize = 48; // 5 x LARGE_INTEGER + ULONG InterruptCount + padding
        const int intSize = 24;  // 6 x ULONG
        var result = new CpuCounters[cpuCount];
        IntPtr perf = Marshal.AllocHGlobal(perfSize * cpuCount);
        IntPtr ints = Marshal.AllocHGlobal(intSize * cpuCount);
        try
        {
            int st1 = NtQuerySystemInformation(SystemProcessorPerformanceInformation, perf, perfSize * cpuCount, out int len1);
            int st2 = NtQuerySystemInformation(SystemInterruptInformation, ints, intSize * cpuCount, out int len2);
            if (st1 != 0) throw new InvalidOperationException($"NtQuerySystemInformation(8) failed: 0x{st1:X8}");
            int n1 = Math.Min(cpuCount, len1 / perfSize);
            int n2 = st2 == 0 ? Math.Min(cpuCount, len2 / intSize) : 0;
            for (int i = 0; i < cpuCount; i++)
            {
                if (i >= n1) { result[i] = new CpuCounters(0, 0, 0, 0, 0, 0, 0); continue; }
                IntPtr p = perf + i * perfSize;
                uint dpcCount = i < n2 ? (uint)Marshal.ReadInt32(ints + i * intSize + 4) : 0;
                result[i] = new CpuCounters(
                    Marshal.ReadInt64(p, 0), Marshal.ReadInt64(p, 8), Marshal.ReadInt64(p, 16),
                    Marshal.ReadInt64(p, 24), Marshal.ReadInt64(p, 32),
                    (uint)Marshal.ReadInt32(p, 40), dpcCount);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(perf);
            Marshal.FreeHGlobal(ints);
        }
        return result;
    }
}

/// <summary>
/// The hard-page-fault rate, Windows' \Memory\Pages Input/sec, sampled through PDH.
/// <para>
/// PDH rather than System.Diagnostics.PerformanceCounter because that type is not part of the shared
/// framework this project builds against, and the core project takes no NuGet packages on purpose. The
/// counter name is added with PdhAddEnglishCounter, so the English path resolves on a non-English Windows
/// instead of depending on a localized object name.
/// </para>
/// <para>
/// Fail-closed throughout: <see cref="TryOpen"/> returns null when PDH or the counter is unavailable, and
/// <see cref="Read"/> returns null rather than a guessed zero, so a machine where the counter cannot be
/// read is not reported as one with no paging.
/// </para>
/// </summary>
public sealed class PagesInputSampler : IDisposable
{
    /// <summary>Pages read from disk to resolve hard page faults, per second.</summary>
    public const string CounterPath = @"\Memory\Pages Input/sec";

    /// <summary>PDH_FMT_DOUBLE from pdh.h: return the computed value as a double.</summary>
    private const uint PdhFmtDouble = 0x00000200;

    /// <summary>PDH_CSTATUS_VALID_DATA from pdhmsg.h: the value is valid, unchanged since the last read.</summary>
    private const uint PdhCStatusValidData = 0x0;

    /// <summary>PDH_CSTATUS_NEW_DATA from pdhmsg.h: the value is valid and newer than the last read.</summary>
    private const uint PdhCStatusNewData = 0x1;

    private IntPtr _query;
    private IntPtr _counter;

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int PdhOpenQueryW(string? dataSource, UIntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, UIntPtr userData,
        out IntPtr counter);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern int PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type,
        out PdhFmtCounterValue value);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern int PdhCloseQuery(IntPtr query);

    /// <summary>
    /// PDH_FMT_COUNTERVALUE in its x64 layout: a DWORD status at offset 0, then a union whose widest member
    /// is 8 bytes and 8-byte aligned, so the double sits at offset 8 and the struct is 16 bytes. Only the
    /// x64 layout is asserted here; <see cref="TryOpen"/> refuses a 32-bit process rather than read a value
    /// from an offset nobody has verified.
    /// </summary>
    [StructLayout(LayoutKind.Explicit)]
    private struct PdhFmtCounterValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
    }

    private PagesInputSampler(IntPtr query, IntPtr counter)
    {
        _query = query;
        _counter = counter;
    }

    /// <summary>Opens the query and adds the counter, or null when either step fails.</summary>
    public static PagesInputSampler? TryOpen()
    {
        // The struct below is the x64 layout only, so a 32-bit process gets no figure at all.
        if (!Environment.Is64BitProcess) return null;

        IntPtr query = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null, UIntPtr.Zero, out query) != 0) return null;
            if (PdhAddEnglishCounterW(query, CounterPath, UIntPtr.Zero, out IntPtr counter) != 0)
            {
                PdhCloseQuery(query);
                // Cleared so the catch below can never close the same query twice.
                query = IntPtr.Zero;
                return null;
            }
            return new PagesInputSampler(query, counter);
        }
        catch
        {
            // pdh.dll absent, or a counter provider threw while being loaded: the scan carries on without it.
            if (query != IntPtr.Zero)
            {
                try { PdhCloseQuery(query); } catch { }
            }
            return null;
        }
    }

    /// <summary>
    /// First collection. A rate counter needs two collections before a rate can be computed, so this is
    /// called before the sample window and <see cref="Read"/> after it.
    /// </summary>
    public void Prime()
    {
        if (_query == IntPtr.Zero) return;
        try { PdhCollectQueryData(_query); } catch { }
    }

    /// <summary>The rate since <see cref="Prime"/>, or null when PDH will not produce a valid one.</summary>
    public double? Read()
    {
        if (_query == IntPtr.Zero) return null;
        try
        {
            if (PdhCollectQueryData(_query) != 0) return null;
            if (PdhGetFormattedCounterValue(_counter, PdhFmtDouble, IntPtr.Zero, out PdhFmtCounterValue value) != 0)
                return null;
            if (value.CStatus > PdhCStatusNewData) return null;
            return double.IsFinite(value.DoubleValue) && value.DoubleValue >= 0 ? value.DoubleValue : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        IntPtr query = _query;
        _query = IntPtr.Zero;
        _counter = IntPtr.Zero;
        if (query == IntPtr.Zero) return;
        try { PdhCloseQuery(query); } catch { }
    }
}

/// <summary>Rates between two counter snapshots.</summary>
public sealed record CpuRates(int Cpu, double InterruptsPerSec, double DpcsPerSec, double IsrPercent, double DpcPercent)
{
    public static CpuRates[] Between(CpuCounters[] a, CpuCounters[] b, double seconds)
    {
        var r = new CpuRates[Math.Min(a.Length, b.Length)];
        for (int i = 0; i < r.Length; i++)
        {
            // KernelTime includes idle time, so kernel + user = all time on that CPU.
            double total = (b[i].KernelTime - a[i].KernelTime) + (b[i].UserTime - a[i].UserTime);
            double isr = b[i].InterruptTime - a[i].InterruptTime;
            double dpc = b[i].DpcTime - a[i].DpcTime;
            r[i] = new CpuRates(i,
                unchecked(b[i].InterruptCount - a[i].InterruptCount) / seconds,
                unchecked(b[i].DpcCount - a[i].DpcCount) / seconds,
                total > 0 ? isr * 100 / total : 0,
                total > 0 ? dpc * 100 / total : 0);
        }
        return r;
    }
}
