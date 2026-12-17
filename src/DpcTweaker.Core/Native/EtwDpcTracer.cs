using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using DpcTweaker.Core.Diagnostics;

namespace DpcTweaker.Core.Native;

/// <summary>
/// Everything one trace produced: the summary the UI reads, and the raw samples a benchmark needs to
/// subtract kernel work from its own window.
/// </summary>
/// <param name="SamplesDropped">
/// Samples seen after the retention cap was reached. The summary is built from the retained samples, so a
/// non-zero value means both it and <c>Samples</c> describe the retained window rather than the whole
/// trace. A caller that needs full coverage must check this, not assume it.
/// </param>
public sealed record EtwTraceCapture(
    EtwTraceSummary Summary,
    IReadOnlyList<EtwSample> Samples,
    long QpcFrequency,
    double ElapsedSeconds,
    int SamplesDropped)
{
    /// <summary>
    /// What ProcessTrace returned. Zero is a clean stop; the close-pending code is the normal result of
    /// stopping a session from another thread. Anything else means events stopped arriving for a reason,
    /// so an empty summary must be read as "the trace failed", not as "the machine is quiet".
    /// </summary>
    public uint ProcessTraceStatus { get; init; }

    /// <summary>
    /// Events the kernel session lost before they reached this consumer, from the session properties
    /// returned when the trace stopped. Non-zero means the raw samples are incomplete.
    /// </summary>
    public long EventsLost { get; init; }

    /// <summary>
    /// Real-time buffers the session dropped because this consumer could not keep up, from the same
    /// session properties. Non-zero means events are missing from the trace.
    /// </summary>
    public long RealTimeBuffersLost { get; init; }
}

/// <summary>
/// A live kernel ETW session that reports ISR and DPC durations per CPU, attributed to a driver.
/// <para>
/// This is the piece Windows does not expose any other way. Per-CPU counters say how much time went to
/// DPCs; only kernel tracing says <b>which driver</b> spent it and <b>how long one call took</b>. So the
/// class is deliberately thin: it starts a private system-logger session, consumes PerfInfo events on a
/// background thread, and hands the bytes to <see cref="EtwAnalyzer"/>, which owns every decision.
/// </para>
/// <para>
/// Fail-closed everywhere. Every reason the session cannot run - a non-Windows or 32-bit process, no
/// elevation, a structure whose size is not the verified x64 size, StartTrace refused - comes back as a
/// null tracer with a reason, never as an exception and never as an empty trace that would read as a
/// quiet machine.
/// </para>
/// <para>
/// The constants used here were checked against evntrace.h. Note that EVENT_TRACE_FLAG_INTERRUPT is
/// 0x00000040; 0x20000000 is EVENT_TRACE_FLAG_ENABLE_RESERVE and would capture no interrupts at all.
/// </para>
/// </summary>
public sealed class EtwDpcTracer : IDisposable
{
    /// <summary>The session name: fixed, so an orphaned session from a crashed run can be stopped by name.</summary>
    public const string SessionName = "StutterGuardDpcTrace";

    /// <summary>
    /// The PerfInfo provider. Events are filtered on it so unrelated system events never reach the parser.
    /// </summary>
    public static readonly Guid PerfInfoProviderGuid = new("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc");

    /// <summary>
    /// A fixed GUID for Stutter Guard's own session. Not SystemTraceControlGuid: that name belongs to the
    /// NT Kernel Logger, and claiming it would collide with anything else on the machine that wants it.
    /// </summary>
    public static readonly Guid PrivateLoggerGuid = new("6b0e7d2c-1a34-4f6b-9c58-2d7e9a4b3f01");

    /// <summary>
    /// Raw sample retention cap. A noisy 60-second trace can produce millions of events, and a list that
    /// grows without bound would OOM the process it is meant to be measuring. Past the cap the summary
    /// still advances (it is built from the retained samples) and the overflow is counted.
    /// </summary>
    public const int MaxSamples = 500_000;

    /// <summary>Verified x64 size of EVENT_TRACE_PROPERTIES.</summary>
    public const int PropertiesSize = 120;

    /// <summary>Verified x64 size of EVENT_TRACE_LOGFILEW.</summary>
    public const int LogfileSize = 448;

    /// <summary>Verified x64 size of EVENT_HEADER.</summary>
    public const int EventHeaderSize = 80;

    /// <summary>Verified x64 size of EVENT_RECORD.</summary>
    public const int EventRecordSize = 112;

    /// <summary>
    /// ERROR_CTX_CLOSE_PENDING, what ProcessTrace returns when another thread stops the session it is
    /// consuming: a close is pending, so it is a clean stop and not a failed trace.
    /// winerror.h: <c>#define ERROR_CTX_CLOSE_PENDING          7007L</c>
    /// </summary>
    public const uint ErrorCtxClosePending = 7007;

    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceSystemLoggerMode = 0x02000000;

    // evntrace.h: EVENT_TRACE_FLAG_DPC 0x20, EVENT_TRACE_FLAG_INTERRUPT 0x40.
    private const uint EventTraceFlagDpc = 0x00000020;
    private const uint EventTraceFlagInterrupt = 0x00000040;

    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceControlStop = 1;

    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const uint ProcessTraceModeRawTimestamp = 0x00001000;

    private const int BufferSizeKb = 64;
    private const ulong InvalidProcessTraceHandle = unchecked((ulong)-1);
    private const int SystemModuleInformation = 11;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int MaxModuleTableBytes = 64 * 1024 * 1024;

    private readonly EventRecordCallback _callback;
    private readonly object _gate = new();
    private readonly List<EtwSample> _samples = new(MaxSamples);
    private readonly byte[] _payload = new byte[64];
    private readonly long _qpcFrequency;
    private readonly long _startQpc;

    private IntPtr _properties;
    private IntPtr _sessionNamePtr;
    private EVENT_TRACE_LOGFILE _logfile;
    private Thread? _thread;
    private IReadOnlyList<KernelModule> _modules = Array.Empty<KernelModule>();
    private ulong _sessionHandle;
    private ulong _traceHandle;
    private int _dropped;
    private int _stopped;
    private int _disposed;

    private EtwDpcTracer(long qpcFrequency)
    {
        _qpcFrequency = qpcFrequency;
        _startQpc = Stopwatch.GetTimestamp();
        // Held in an instance field for the whole life of the tracer: native code keeps the function
        // pointer ProcessTrace was given, and a delegate that is only a local can be collected while
        // the trace thread is still calling it.
        _callback = OnEventRecord;
    }

    /// <summary>
    /// Starts the session, or returns null with the reason it could not start.
    /// </summary>
    public static EtwDpcTracer? TryStart(out string? error)
    {
        error = null;

        if (!OperatingSystem.IsWindows())
        {
            error = "Kernel ETW tracing is only available on Windows.";
            return null;
        }
        if (!Environment.Is64BitProcess)
        {
            error = "The ETW structures used here are the x64 layout only, so a 32-bit process cannot trace.";
            return null;
        }
        if (!IsElevated())
        {
            error = "Kernel ETW tracing needs administrator rights: Windows will not start a system logger " +
                    "session for an unelevated process.";
            return null;
        }

        // Sizes are checked before any native call: a wrong layout must not be able to corrupt a buffer
        // that the kernel writes into.
        string? layout = CheckLayouts();
        if (layout is not null)
        {
            error = layout;
            return null;
        }

        long frequency = Stopwatch.Frequency;
        if (frequency <= 0)
        {
            error = "This machine reports no performance-counter frequency, so no duration could be computed.";
            return null;
        }

        var tracer = new EtwDpcTracer(frequency);
        try
        {
            tracer.Start();
            return tracer;
        }
        catch (Exception ex)
        {
            tracer.Dispose();
            error = ex.Message;
            return null;
        }
    }

    /// <summary>Microsoft's per-routine budget, quoted with every figure the UI shows.</summary>
    public static double DpcBudgetUs => LatencyTriage.DpcBudgetUs;

    /// <summary>Microsoft's per-routine ISR budget.</summary>
    public static double IsrBudgetUs => LatencyTriage.IsrBudgetUs;

    /// <summary>The kernel modules the last trace resolved against, sorted by base address.</summary>
    public IReadOnlyList<KernelModule> Modules => _modules;

    /// <summary>
    /// The status ProcessTrace returned. A non-zero value other than the close-pending code means events
    /// stopped arriving for a reason, which a caller can report instead of trusting an empty summary.
    /// </summary>
    public uint ProcessTraceStatus { get; private set; }

    /// <summary>
    /// The clean gate for a finished trace: it is clean only when ProcessTrace ended normally (or on
    /// the close-pending stop) and nothing was dropped at any layer. Any lost sample, event, or buffer
    /// means the trace is incomplete and must not be trusted as a measurement.
    /// </summary>
    public static bool IsClean(uint processTraceStatus, long samplesDropped, long eventsLost,
        long realTimeBuffersLost) =>
        (processTraceStatus == 0 || processTraceStatus == ErrorCtxClosePending)
        && samplesDropped == 0
        && eventsLost == 0
        && realTimeBuffersLost == 0;

    /// <summary>
    /// Stops the session and returns the summary plus the raw samples. Safe to call once; further calls
    /// return the same data because the session is already stopped.
    /// </summary>
    public EtwTraceCapture StopAndSummarize()
    {
        long stopQpc = Stopwatch.GetTimestamp();
        StopSession();

        // ControlTraceW updated the session properties on stop, including the loss counters.
        uint eventsLost = 0;
        uint realTimeBuffersLost = 0;
        IntPtr properties = _properties;
        if (properties != IntPtr.Zero)
        {
            try
            {
                EVENT_TRACE_PROPERTIES stats = Marshal.PtrToStructure<EVENT_TRACE_PROPERTIES>(properties);
                eventsLost = stats.EventsLost;
                realTimeBuffersLost = stats.RealTimeBuffersLost;
            }
            catch
            {
                // Unreadable properties leave the counters at zero; the status check still governs.
            }
        }

        EtwSample[] samples;
        int dropped;
        lock (_gate)
        {
            samples = _samples.ToArray();
            dropped = _dropped;
        }

        double elapsed = _qpcFrequency > 0 ? (stopQpc - _startQpc) / (double)_qpcFrequency : 0;
        EtwTraceSummary summary = EtwAnalyzer.Summarize(samples, _modules, _qpcFrequency, elapsed);
        return new EtwTraceCapture(summary, samples, _qpcFrequency, elapsed, dropped)
        {
            ProcessTraceStatus = this.ProcessTraceStatus,
            EventsLost = eventsLost,
            RealTimeBuffersLost = realTimeBuffersLost,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { StopSession(); } catch { }

        IntPtr properties = _properties;
        _properties = IntPtr.Zero;
        if (properties != IntPtr.Zero)
        {
            try { Marshal.FreeHGlobal(properties); } catch { }
        }

        IntPtr name = _sessionNamePtr;
        _sessionNamePtr = IntPtr.Zero;
        if (name != IntPtr.Zero)
        {
            try { Marshal.FreeHGlobal(name); } catch { }
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Starts the logger and the consuming thread. Throws only here, inside <see cref="TryStart"/>, where
    /// the message becomes the caller's error text.
    /// </summary>
    private void Start()
    {
        _properties = AllocateProperties();

        // A previous run that was killed, or a crash inside this one, leaves the session behind. Windows
        // refuses a second session with the same name, so it is stopped by name before anything starts.
        // The return code is deliberately ignored: "no such session" is the normal case.
        try { ControlTraceW(0, SessionName, _properties, EventTraceControlStop); } catch { }

        uint status = StartTraceW(out _sessionHandle, SessionName, _properties);
        if (status != 0)
        {
            throw new InvalidOperationException(
                $"StartTraceW refused the '{SessionName}' session (0x{status:X8}: {DescribeStatus(status)}).");
        }

        _sessionNamePtr = Marshal.StringToHGlobalUni(SessionName);
        _logfile = new EVENT_TRACE_LOGFILE
        {
            LoggerName = _sessionNamePtr,
            ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord | ProcessTraceModeRawTimestamp,
            EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callback),
            Context = IntPtr.Zero,
        };

        _traceHandle = OpenTraceW(ref _logfile);
        if (_traceHandle == InvalidProcessTraceHandle)
        {
            int last = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"OpenTraceW could not open the real-time session ({last}: {DescribeStatus((uint)last)}).");
        }

        // Modules are read after the session is running and before the first event is parsed: a driver
        // that loads later stays "unknown" rather than being attributed to whichever range happens to be
        // closest, which is the honest answer for a pointer nobody can name.
        _modules = SnapshotModules();

        _thread = new Thread(ProcessTraceLoop)
        {
            IsBackground = true,
            Name = "StutterGuard kernel ETW",
        };
        _thread.Start();
    }

    /// <summary>Blocks until the session is stopped; ETW calls the callback for every event meanwhile.</summary>
    private void ProcessTraceLoop()
    {
        try
        {
            ulong handle = _traceHandle;
            ProcessTraceStatus = ProcessTrace(ref handle, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            ProcessTraceStatus = uint.MaxValue;
        }
    }

    /// <summary>
    /// Stops the session once, waits for the consuming thread, then closes the trace handle. Every step is
    /// guarded: Dispose and a failed start must both be able to run it without throwing.
    /// </summary>
    private void StopSession()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;

        try
        {
            if (_properties != IntPtr.Zero)
                ControlTraceW(0, SessionName, _properties, EventTraceControlStop);
        }
        catch { }

        Thread? thread = _thread;
        _thread = null;
        if (thread is not null)
        {
            try { thread.Join(5000); } catch { }
        }

        ulong handle = _traceHandle;
        _traceHandle = 0;
        if (handle != 0 && handle != InvalidProcessTraceHandle)
        {
            try { CloseTrace(handle); } catch { }
        }
    }

    /// <summary>
    /// The event callback. Runs on the trace thread with the kernel's buffer still owned by ETW, so it
    /// copies out what it needs, parses, and returns: nothing may escape it.
    /// </summary>
    private void OnEventRecord(IntPtr eventRecord)
    {
        try
        {
            if (eventRecord == IntPtr.Zero) return;

            EVENT_RECORD record = Marshal.PtrToStructure<EVENT_RECORD>(eventRecord);
            if (record.EventHeader.ProviderId != PerfInfoProviderGuid) return;

            int length = record.UserDataLength;
            if (length <= 0 || record.UserData == IntPtr.Zero) return;

            // PerfInfo DPC/ISR payloads are 16 to 21 bytes; only InitialTime and Routine are needed, so a
            // longer payload is clipped rather than copied whole. The buffer is reused because every
            // callback runs on the one trace thread, and allocating 64 bytes per event on a busy machine
            // would make the tracer part of the problem.
            int copy = Math.Min(length, _payload.Length);
            Marshal.Copy(record.UserData, _payload, 0, copy);

            if (!EtwAnalyzer.TryParsePerfInfoPayload(record.EventHeader.EventDescriptor.Opcode, _payload.AsSpan(0, copy),
                    record.BufferContext.ProcessorNumber, record.EventHeader.TimeStamp, _qpcFrequency,
                    out EtwSample sample))
            {
                return;
            }

            lock (_gate)
            {
                if (_samples.Count >= MaxSamples)
                {
                    _dropped++;
                    return;
                }
                _samples.Add(sample);
            }
        }
        catch
        {
            // An exception must never cross back into ETW: that would take the trace thread down.
        }
    }

    /// <summary>
    /// EVENT_TRACE_PROPERTIES followed by the session name, as the SDK's own sample builds it. Wnode
    /// carries the private GUID, ClientContext 1 (QPC timestamps) and WNODE_FLAG_TRACED_GUID.
    /// </summary>
    private static IntPtr AllocateProperties()
    {
        int size = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int nameBytes = (SessionName.Length + 1) * sizeof(char);
        int total = size + nameBytes;

        IntPtr buffer = Marshal.AllocHGlobal(total);
        try
        {
            // Padding bytes in the struct are not written by StructureToPtr, so the block starts zeroed.
            for (int i = 0; i < total; i++) Marshal.WriteByte(buffer, i, 0);

            var properties = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER
                {
                    BufferSize = (uint)total,
                    Guid = PrivateLoggerGuid,
                    ClientContext = 1,
                    Flags = WnodeFlagTracedGuid,
                },
                BufferSize = BufferSizeKb,
                LogFileMode = EventTraceRealTimeMode | EventTraceSystemLoggerMode,
                EnableFlags = EventTraceFlagDpc | EventTraceFlagInterrupt,
                LogFileNameOffset = 0,
                LoggerNameOffset = (uint)size,
            };
            Marshal.StructureToPtr(properties, buffer, false);

            for (int i = 0; i < SessionName.Length; i++)
                Marshal.WriteInt16(buffer, size + i * sizeof(char), SessionName[i]);
            Marshal.WriteInt16(buffer, size + SessionName.Length * sizeof(char), 0);

            return buffer;
        }
        catch
        {
            Marshal.FreeHGlobal(buffer);
            throw;
        }
    }

    /// <summary>
    /// Reads the loaded-module table. An empty list on any failure is the fail-closed answer: attribution
    /// then reads "unknown" instead of blaming a driver the query never named.
    /// </summary>
    private static IReadOnlyList<KernelModule> SnapshotModules()
    {
        try
        {
            int size = 256 * 1024;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    int status = NtQuerySystemInformation(SystemModuleInformation, buffer, size, out int needed);
                    if (status == 0)
                    {
                        int take = needed > 0 && needed <= size ? needed : size;
                        var bytes = new byte[take];
                        Marshal.Copy(buffer, bytes, 0, take);
                        return EtwAnalyzer.ParseSystemModules(bytes);
                    }

                    if (status != StatusInfoLengthMismatch || needed <= size) return Array.Empty<KernelModule>();
                    size = needed + (64 * 1024);
                    if (size > MaxModuleTableBytes) return Array.Empty<KernelModule>();
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch
        {
            // ntdll absent or the query refused: no attribution, and the summary says "unknown".
        }
        return Array.Empty<KernelModule>();
    }

    /// <summary>
    /// The layout check <see cref="TryStart"/> runs, exposed so a self test can prove the struct
    /// declarations on this machine without starting a session. Null means every size matched.
    /// </summary>
    public static string? VerifyLayout() => CheckLayouts();

    private static string? CheckLayouts()
    {
        int properties = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        if (properties != PropertiesSize)
            return $"EVENT_TRACE_PROPERTIES is {properties} bytes here, expected {PropertiesSize} on x64.";

        int logfile = Marshal.SizeOf<EVENT_TRACE_LOGFILE>();
        if (logfile != LogfileSize)
            return $"EVENT_TRACE_LOGFILEW is {logfile} bytes here, expected {LogfileSize} on x64.";

        int header = Marshal.SizeOf<EVENT_HEADER>();
        if (header != EventHeaderSize)
            return $"EVENT_HEADER is {header} bytes here, expected {EventHeaderSize} on x64.";

        int record = Marshal.SizeOf<EVENT_RECORD>();
        if (record != EventRecordSize)
            return $"EVENT_RECORD is {record} bytes here, expected {EventRecordSize} on x64.";

        // EtwAnalyzer.ModuleInformationSize (296) is a compile-time constant and cannot be wrong at
        // runtime; the self test asserts it instead of checking it here, where it would be dead code.
        return null;
    }

    private static bool IsElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string DescribeStatus(uint status)
    {
        switch (status)
        {
            case 5: return "access denied";
            case 87: return "invalid parameter";
            case 183: return "a session with this name already exists";
            default: return "see the Windows error code";
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(IntPtr eventRecord);

    /// <summary>WNODE_HEADER, x64: 48 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public ulong TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    /// <summary>EVENT_TRACE_PROPERTIES, x64: 120 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    /// <summary>EVENT_DESCRIPTOR, x64: 16 bytes - Id, Version, Channel, Level, Opcode, Task, Keyword.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    /// <summary>EVENT_HEADER, x64: 80 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    /// <summary>ETW_BUFFER_CONTEXT: 4 bytes - ProcessorNumber, Alignment, LoggerId.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    /// <summary>EVENT_RECORD, x64: 112 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    /// <summary>
    /// EVENT_TRACE (the one EVENT_TRACE_LOGFILEW embeds), x64: 88 bytes. Kept opaque because OpenTrace
    /// fills it in and nothing here reads it; the size is what keeps the following fields at their real
    /// offsets, and it is asserted at startup.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 88)]
    private struct EVENT_TRACE_CURRENT
    {
    }

    /// <summary>TRACE_LOGFILE_HEADER, x64: 280 bytes. Filled in by OpenTrace, never read here.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 280)]
    private struct TRACE_LOGFILE_HEADER
    {
    }

    /// <summary>
    /// EVENT_TRACE_LOGFILEW, x64: 448 bytes. Field order and offsets are the SDK's:
    /// LogFileName @0, LoggerName @8, CurrentTime @16, BuffersRead @24, ProcessTraceMode @28,
    /// CurrentEvent @32 (88), LogfileHeader @120 (280), BufferCallback @400, BufferSize @408,
    /// Filled @412, EventsLost @416, EventRecordCallback @424, IsKernelTrace @432, Context @440.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_LOGFILE
    {
        public IntPtr LogFileName;
        public IntPtr LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE_CURRENT CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ControlTraceW(ulong traceHandle, string? instanceName, IntPtr properties,
        uint controlCode);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILE logfile);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint ProcessTrace(ref ulong handleArray, uint handleCount, IntPtr startTime,
        IntPtr endTime);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length,
        out int returnLength);
}
