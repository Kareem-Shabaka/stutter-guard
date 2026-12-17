using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using DpcTweaker.Core;
using DpcTweaker.Core.Detection;
using DpcTweaker.Core.Diagnostics;
using DpcTweaker.Core.Infra;
using DpcTweaker.Core.Interrupts;
using DpcTweaker.Core.Model;
using DpcTweaker.Core.Native;
using DpcTweaker.Core.Reports;
using DpcTweaker.Core.Tweaks;

namespace DpcTweaker.UI;

public abstract class PageViewModel : ObservableObject
{
    private string _message = "";
    private bool _busy;

    protected PageViewModel(string title, string icon)
    {
        Title = title;
        Icon = icon;
    }

    public string Title { get; }

    /// <summary>A Segoe Fluent Icons / MDL2 glyph for the navigation rail.</summary>
    public string Icon { get; }

    /// <summary>
    /// Shown beside the page name in the navigation rail when the page owns a setting whose scope
    /// the user would otherwise have to remember. Empty for pages that own nothing: "the user should
    /// not have to remember information from one part of the interface to another" (NN/g heuristic 6),
    /// and a tier that only appears once you are on the tab is exactly that kind of memory.
    /// </summary>
    public virtual string ScopeBadge => "";

    public bool HasScopeBadge => ScopeBadge.Length > 0;

    public string Message
    {
        get => _message;
        set => Set(ref _message, value);
    }

    public bool HasMessage => !string.IsNullOrEmpty(_message);

    public bool Busy
    {
        get => _busy;
        protected set => Set(ref _busy, value);
    }

    public virtual Task RefreshAsync() => Task.CompletedTask;
}

public sealed class InfoLine
{
    public InfoLine(string label, string value)
    {
        Label = label;
        Value = value;
    }

    public string Label { get; }
    public string Value { get; }
}

/// <summary>
/// One row of the driver latency table: what one trace attributed to one driver, already formatted
/// for display. <see cref="OverBudget"/> is the only judgement the row carries, and it is the whole
/// point of the table: a row is flagged when a single DPC or ISR crossed Microsoft's budget, not when
/// the driver happens to be busy.
/// </summary>
public sealed class EtwDriverRow
{
    public EtwDriverRow(DriverEtwStats stats)
    {
        Driver = stats.Name;
        MobilityText = stats.Mobility switch
        {
            DriverMobility.Movable => "Movable",
            DriverMobility.Unmovable => "Unmovable",
            _ => "Unknown",
        };
        MaxDpcText = FormatUs(stats.MaxDpcUs);
        P99DpcText = FormatUs(stats.P99DpcUs);
        MaxIsrText = FormatUs(stats.MaxIsrUs);
        CountText = (stats.DpcCount + stats.IsrCount).ToString("N0", CultureInfo.CurrentCulture);
        CpusText = stats.CpusSeen.Count == 0
            ? "-"
            : string.Join(", ", stats.CpusSeen.Take(8)) +
              (stats.CpusSeen.Count > 8 ? " +" + (stats.CpusSeen.Count - 8).ToString(CultureInfo.CurrentCulture) : "");
        OverBudget = stats.MaxDpcUs > EtwDpcTracer.DpcBudgetUs || stats.MaxIsrUs > EtwDpcTracer.IsrBudgetUs;
    }

    public string Driver { get; }
    public string MobilityText { get; }
    public string MaxDpcText { get; }
    public string P99DpcText { get; }
    public string MaxIsrText { get; }
    public string CountText { get; }
    public string CpusText { get; }
    public bool OverBudget { get; }

    /// <summary>Microseconds with the unit, in the same form the rest of the page uses.</summary>
    public static string FormatUs(double microseconds) =>
        microseconds.ToString("0.0", CultureInfo.CurrentCulture) + " \u00B5s";
}

public sealed class HomePageViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _cts;
    private bool _runningBench;
    private double _benchProgress;
    private string _benchProgressText = "";
    private string _benchStatus = "";
    private bool _hasBench;

    public HomePageViewModel(MainViewModel main) : base("Home", "\uE80F")
    {
        _main = main;
        SaveReportCommand = new RelayCommand(SaveReport);
        RescanCommand = new RelayCommand(() => _ = _main.InitializeAsync());
        RunBenchmarkCommand = new RelayCommand(() => _ = RunBenchmarkAsync(), () => !RunningBench);
        CancelBenchmarkCommand = new RelayCommand(() => _cts?.Cancel(), () => RunningBench);
        ForgetBenchmarkCommand = new RelayCommand(ForgetBenchmark, () => !RunningBench && HasBench);
        SubmitReportCommand = new RelayCommand(() => _ = SubmitReportAsync());
        SendFeedbackCommand = new RelayCommand(() => _ = SendFeedbackAsync());
        ReportBugCommand = SendFeedbackCommand;
        HealDriftedCommand = new RelayCommand(() => _ = HealDriftedAsync(), () => HasDrift && !Busy);
        OpenSafetyCommand = new RelayCommand(() => _main.SelectedPage = _main.Safety);
        RemoveMpoCommand = new RelayCommand(() => _ = RemoveMpoAsync(), () => HasMpoOverride && !Busy);
        KeepMpoCommand = new RelayCommand(KeepMpo, () => HasMpoOverride && !Busy);
        RunTriageCommand = new RelayCommand(() => _ = RunTriageAsync(), () => !Busy);
        RunEtwTraceCommand = new RelayCommand(StartEtwTrace, () => !RunningEtwTrace);
        StopEtwTraceCommand = new RelayCommand(StopEtwTrace, () => RunningEtwTrace);
    }

    private DriftReport _drift = DriftReport.Clean;
    private string _driftMessage = "";

    /// <summary>Drift report from the last scan (startup, rescan, or after a heal).</summary>
    public DriftReport Drift
    {
        get => _drift;
        private set
        {
            if (!Set(ref _drift, value)) return;
            OnPropertyChanged(nameof(HasDrift));
            OnPropertyChanged(nameof(DriftHeadline));
            OnPropertyChanged(nameof(DriftDetail));
            OnPropertyChanged(nameof(DriftSubsystems));
            HealDriftedCommand.Refresh();
        }
    }

    public bool HasDrift => _drift.HasDrift;
    public string DriftHeadline => _drift.Headline;
    public string DriftDetail => _drift.Detail;

    /// <summary>"Affected: GPU driver keys (2), Interrupts / MSI (4)."</summary>
    public string DriftSubsystems => _drift.HasDrift ? "Affected: " + _drift.SubsystemText + "." : "";
    public ObservableCollection<InfoLine> DriftLines { get; } = new();

    public string DriftMessage { get => _driftMessage; private set => Set(ref _driftMessage, value); }

    public RelayCommand HealDriftedCommand { get; }
    public RelayCommand OpenSafetyCommand { get; }

    /// <summary>Re-scans for drift. Read-only; cheap enough to run on startup and on rescan.</summary>
    public void RefreshDrift()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        var report = engine.ScanDrift();
        DriftLines.Clear();
        foreach (var t in report.Drifted.Take(40))
            DriftLines.Add(new InfoLine(t.Info.Module, t.Info.Title));
        Drift = report;
        _main.OnDriftScanned(report.Count);
    }

    private async Task HealDriftedAsync()
    {
        var engine = _main.Engine;
        if (engine is null || !HasDrift) return;
        var drifted = _drift.Drifted.ToList();
        if (!_main.Ui.Confirm("Re-apply drifted tweaks",
                (DriftHeadline.Length > 0 ? DriftHeadline + "\n\n" : "") + DriftDetail +
                "\n\nSome of these need a restart to take effect. Re-apply now?"))
            return;

        Busy = true;
        DriftMessage = "Re-applying " + drifted.Count + " tweak(s)...";
        try
        {
            var progress = new Progress<string>(s => DriftMessage = s);
            var results = await Task.Run(() => engine.Heal(drifted, progress));
            int ok = results.Count(r => r.Ok);
            var failed = results.Where(r => !r.Ok).ToList();
            DriftMessage = $"Re-applied {ok} of {results.Count}." +
                           (failed.Count > 0 ? " Failed: " + string.Join("; ", failed.Select(f => $"{f.Tweak.Info.Title}: {f.Error}")) : "") +
                           (engine.LastFinishErrors.Count > 0 ? " " + string.Join(" ", engine.LastFinishErrors) : "");
            if (results.Any(r => r.Ok && r.Tweak.Info.NeedsReboot)) _main.ForceRestartNeeded();
            // A failed follow-up (the adapter restart behind a NIC property) is a change that is on disk
            // and not in effect: exactly the case the restart banner exists for.
            if (engine.LastFinishErrors.Count > 0) _main.ForceRestartNeeded();
            await _main.RefreshAllAsync();
            RefreshDrift();
            RefreshMpo();
        }
        catch (Exception ex)
        {
            DriftMessage = "Re-apply failed: " + ex.Message;
            Log.Error("Home HealDrifted failed: " + ex);
        }
        finally
        {
            Busy = false;
            HealDriftedCommand.Refresh();
        }
    }

    // ---------------------------------------------------------------- latency triage

    /// <summary>Costs found on this machine that the tweaks cannot remove, worst first.</summary>
    public ObservableCollection<TriageFinding> Triage { get; } = new();

    private string _triageMessage = "";

    public string TriageMessage
    {
        get => _triageMessage;
        private set => Set(ref _triageMessage, value);
    }

    public bool HasTriage => Triage.Count > 0;

    public RelayCommand RunTriageCommand { get; }

    /// <summary>
    /// Samples displays and DPC counters for one window and reports what no tweak can fix.
    /// Deliberately a button, not a startup scan: the sample costs the window and is only useful
    /// when someone is actually chasing a stutter.
    /// </summary>
    private async Task RunTriageAsync()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        Busy = true;
        TriageMessage = "Sampling displays and DPC counters...";
        try
        {
            var found = await Task.Run(() => engine.Triage());
            Triage.Clear();
            foreach (var f in found) Triage.Add(f);
            OnPropertyChanged(nameof(HasTriage));
            TriageMessage = DescribeTriage(found, TweakEngine.TriageSampleWindow);
        }
        catch (Exception ex)
        {
            TriageMessage = "Triage failed: " + ex.Message;
            Log.Error("Triage failed: " + ex);
        }
        finally
        {
            Busy = false;
            RunTriageCommand.Refresh();
        }
    }

    /// <summary>
    /// The line under the findings list. It names the window the figures were measured over, because an
    /// empty result is a statement about one sample rather than about the machine: a quiet desktop has no
    /// interrupt work to find, and work that comes and goes is only visible while it runs. Saying that is
    /// what separates a valid idle result from a scan that did not work.
    /// </summary>
    public static string DescribeTriage(IReadOnlyList<TriageFinding> findings, TimeSpan window)
    {
        if (findings.Count > 0)
            return $"{findings.Count} cost(s) found. Each one is a property of this machine; none is something Stutter Guard changes.";

        int seconds = Math.Max(1, (int)Math.Round(window.TotalSeconds));
        string sample = seconds == 1 ? "one-second sample" : $"{seconds}-second sample";
        return $"Nothing crossed these thresholds in a {sample}. An idle machine has nothing to find here, and " +
               "interrupt work that comes and goes is only visible while it is running - press Check this PC " +
               "again while the stutter is happening.";
    }

    // ---------------------------------------------------------------- driver latency trace (ETW)

    /// <summary>
    /// Fixed capture length. The card answers one question - which driver is spiking right now - and a
    /// trace that could keep running is the background monitor this app promises not to be.
    /// </summary>
    private const int EtwTraceSeconds = 30;

    private CancellationTokenSource? _etwCts;
    private bool _runningEtwTrace;
    private string _etwStatus = "";
    private string _etwSummaryLine = "";
    private bool _hasEtwResults;

    /// <summary>The top drivers from the last trace, worst DPC first.</summary>
    public ObservableCollection<EtwDriverRow> EtwDrivers { get; } = new();

    public bool RunningEtwTrace
    {
        get => _runningEtwTrace;
        private set
        {
            if (!Set(ref _runningEtwTrace, value)) return;
            RunEtwTraceCommand.Refresh();
            StopEtwTraceCommand.Refresh();
        }
    }

    /// <summary>What the trace is doing right now, or exactly why it could not start.</summary>
    public string EtwStatus
    {
        get => _etwStatus;
        private set => Set(ref _etwStatus, value);
    }

    /// <summary>The numbers, in one sentence: window, event count, drivers, and how many crossed a budget.</summary>
    public string EtwSummaryLine
    {
        get => _etwSummaryLine;
        private set => Set(ref _etwSummaryLine, value);
    }

    public bool HasEtwResults
    {
        get => _hasEtwResults;
        private set => Set(ref _hasEtwResults, value);
    }

    public RelayCommand RunEtwTraceCommand { get; }
    public RelayCommand StopEtwTraceCommand { get; }

    /// <summary>
    /// Starts the one capture the user asked for. Nothing here runs on its own: no timer, no startup
    /// hook, no retry. The worker itself stops the session, so both the clock reaching zero and Cancel
    /// end the trace rather than leaving it running; the tracer is disposed in the worker's finally.
    /// </summary>
    private void StartEtwTrace()
    {
        if (RunningEtwTrace) return;

        _etwCts = new CancellationTokenSource();
        RunningEtwTrace = true;
        EtwStatus = "Starting the kernel trace...";
        EtwSummaryLine = "";
        EtwDrivers.Clear();
        HasEtwResults = false;

        CancellationToken token = _etwCts.Token;
        _ = Task.Run(() => TraceWorker(token));
    }

    /// <summary>Cancels early; whatever was captured still gets summarized if a second has passed.</summary>
    private void StopEtwTrace() => _etwCts?.Cancel();

    private void TraceWorker(CancellationToken token)
    {
        EtwDpcTracer? tracer = null;
        try
        {
            tracer = EtwDpcTracer.TryStart(out string? error);
            if (tracer is null)
            {
                // Fail closed. An unelevated process, a refused session or a bad structure layout all
                // arrive here, and none of them may look like a machine with nothing to report.
                string reason = string.IsNullOrWhiteSpace(error)
                    ? "Windows refused the trace session and returned no reason."
                    : error;
                PostEtw(() =>
                {
                    EtwStatus = "The trace did not start. " + reason;
                    EtwSummaryLine = "No events were captured, so this is not evidence that any driver is fine.";
                });
                return;
            }

            long startQpc = Stopwatch.GetTimestamp();
            while (true)
            {
                double elapsed = Stopwatch.GetElapsedTime(startQpc).TotalSeconds;
                if (elapsed >= EtwTraceSeconds || token.IsCancellationRequested) break;

                int remaining = (int)Math.Ceiling(EtwTraceSeconds - elapsed);
                if (remaining < 1) remaining = 1;
                PostEtw(() => EtwStatus =
                    $"Capturing kernel ISR/DPC events... {remaining} s left. Leave the PC doing what it normally does.");
                token.WaitHandle.WaitOne(500);
            }

            bool stoppedEarly = token.IsCancellationRequested;
            EtwTraceCapture capture = tracer.StopAndSummarize();
            ApplyEtwCapture(capture, stoppedEarly);
        }
        catch (Exception ex)
        {
            PostEtw(() =>
            {
                EtwStatus = "The trace failed: " + ex.Message;
                EtwSummaryLine = "No usable data was produced; treat this as a failed trace, not a quiet machine.";
                EtwDrivers.Clear();
                HasEtwResults = false;
            });
            Log.Error("ETW trace failed: " + ex);
        }
        finally
        {
            // Always: the session is stopped and its buffers freed even when the trace threw.
            tracer?.Dispose();
            PostEtw(FinishEtwTrace);
        }
    }

    /// <summary>
    /// Turns a finished capture into the table and the two lines under it. Runs on the trace thread;
    /// only the posting touches bound state.
    /// </summary>
    private void ApplyEtwCapture(EtwTraceCapture capture, bool stoppedEarly)
    {
        uint status = capture.ProcessTraceStatus;
        bool cleanStop = status == 0 || status == EtwDpcTracer.ErrorCtxClosePending;
        double seconds = capture.Summary.ElapsedSeconds;

        if (stoppedEarly && seconds < 1.0)
        {
            PostEtw(() =>
            {
                EtwStatus = "Stopped before a full second had passed, so nothing was measured.";
                EtwSummaryLine = "";
                EtwDrivers.Clear();
                HasEtwResults = false;
            });
            return;
        }

        if (!cleanStop && capture.Summary.SampleCount == 0)
        {
            // An empty summary after a bad ProcessTrace return is a failed trace. Reporting it as
            // "no drivers over budget" would be the exact lie this page exists to avoid.
            PostEtw(() =>
            {
                EtwStatus = $"The trace stopped with Windows error {status} (0x{status:X8}), so no ISR/DPC event was captured.";
                EtwSummaryLine = "No data. Nothing here can be read as a verdict on any driver.";
                EtwDrivers.Clear();
                HasEtwResults = false;
            });
            return;
        }

        EtwTraceSummary summary = capture.Summary;
        int events = summary.SampleCount;
        int drivers = summary.Drivers.Count;
        int overBudget = summary.Drivers.Count(d =>
            d.MaxDpcUs > EtwDpcTracer.DpcBudgetUs || d.MaxIsrUs > EtwDpcTracer.IsrBudgetUs);

        List<EtwDriverRow> rows = summary.Drivers
            .OrderByDescending(d => d.MaxDpcUs)
            .ThenByDescending(d => d.MaxIsrUs)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .Take(15)
            .Select(d => new EtwDriverRow(d))
            .ToList();

        string budgetText = "Budgets: " + EtwDriverRow.FormatUs(EtwDpcTracer.DpcBudgetUs) + " per DPC, " +
                            EtwDriverRow.FormatUs(EtwDpcTracer.IsrBudgetUs) + " per ISR.";
        string summaryText;
        if (events == 0)
        {
            summaryText = seconds.ToString("0.0", CultureInfo.CurrentCulture) +
                          " s captured no ISR/DPC events at all. That is an empty trace, not a clean bill of health: " +
                          "nothing was attributed and nothing was checked.";
        }
        else
        {
            summaryText = seconds.ToString("0.0", CultureInfo.CurrentCulture) + " s, " +
                          events.ToString("N0", CultureInfo.CurrentCulture) + " ISR/DPC events, " +
                          drivers.ToString(CultureInfo.CurrentCulture) + " driver(s) seen, " +
                          overBudget.ToString(CultureInfo.CurrentCulture) + " over budget " +
                          (overBudget > 0
                              ? "(a single DPC or ISR ran longer than Microsoft's budget). "
                              : "(every peak stayed inside Microsoft's budget). ") +
                          budgetText;
            if (capture.SamplesDropped > 0)
                summaryText += " " + capture.SamplesDropped.ToString("N0", CultureInfo.CurrentCulture) +
                               " samples past the retention cap were dropped; every figure here, the per-driver " +
                               "totals included, counts only the samples that were retained.";
        }

        string statusText;
        if (!cleanStop)
            statusText = $"The trace ended with Windows error {status} (0x{status:X8}); the rows below are what arrived before it stopped.";
        else if (stoppedEarly)
            statusText = "Stopped early after " + seconds.ToString("0.0", CultureInfo.CurrentCulture) +
                         " s. The rows below are what was captured so far. Nothing is running now.";
        else
            statusText = $"Finished the {EtwTraceSeconds} s capture. Nothing is running now.";

        PostEtw(() =>
        {
            EtwDrivers.Clear();
            foreach (EtwDriverRow row in rows) EtwDrivers.Add(row);
            EtwStatus = statusText;
            EtwSummaryLine = summaryText;
            HasEtwResults = rows.Count > 0;
        });
    }

    private void PostEtw(Action action) => _main.Ui.Post(action);

    private void FinishEtwTrace()
    {
        _etwCts?.Dispose();
        _etwCts = null;
        RunningEtwTrace = false;
    }

    // ---------------------------------------------------------------- MPO override

    private IReadOnlyList<MpoFinding> _mpo = Array.Empty<MpoFinding>();
    private bool _mpoDismissed;
    private string _mpoMessage = "";

    /// <summary>True when this machine still carries an MPO-disabling override from any source.</summary>
    public bool HasMpoOverride => _mpo.Count > 0 && !_mpoDismissed;

    public string MpoHeadline => _mpo.Count == 1
        ? "MPO overlay is switched off by a registry override"
        : _mpo.Count + " MPO overrides are still on this machine";

    /// <summary>Which values were found and where, so the user can judge before removing them.</summary>
    public string MpoDetail => _mpo.Count == 0 ? "" : MpoOverride.Describe(_mpo);

    public string MpoMessage
    {
        get => _mpoMessage;
        private set => Set(ref _mpoMessage, value);
    }

    public RelayCommand RemoveMpoCommand { get; }
    public RelayCommand KeepMpoCommand { get; }

    /// <summary>Re-checks for MPO overrides. Read-only and cheap: two values per GPU at most.</summary>
    public void RefreshMpo()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        try
        {
            _mpo = engine.MpoOverrides();
            _mpoDismissed = MpoOverride.IsDismissed(engine, _mpo);
        }
        catch (Exception ex)
        {
            Log.Warn("MPO check failed: " + ex.Message);
            _mpo = Array.Empty<MpoFinding>();
        }
        OnPropertyChanged(nameof(HasMpoOverride));
        OnPropertyChanged(nameof(MpoHeadline));
        OnPropertyChanged(nameof(MpoDetail));
        RemoveMpoCommand.Refresh();
        KeepMpoCommand.Refresh();
    }

    /// <summary>"Keep it": leave the registry alone and stop asking about these exact values.</summary>
    private void KeepMpo()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        MpoOverride.Dismiss(engine, _mpo);
        _mpoDismissed = true;
        OnPropertyChanged(nameof(HasMpoOverride));
        RemoveMpoCommand.Refresh();
        KeepMpoCommand.Refresh();
    }

    private async Task RemoveMpoAsync()
    {
        var engine = _main.Engine;
        if (engine is null || !HasMpoOverride) return;

        // Saying yes here is the whole consent step: the values are listed on the card, and the
        // journal records each one before it is deleted, so Revert can put them back.
        if (!_main.Ui.Confirm("Remove the MPO override",
                MpoHeadline + ".\n\nFound: " + MpoDetail + "\n\n" +
                "Removing it puts Multi-Plane Overlay back on Windows default. That is the right call unless this override " +
                "was added to work around a specific problem you still have. Your previous values are recorded first, so " +
                "Revert on the GPU screen puts them straight back.\n\nRemove now?"))
            return;

        Busy = true;
        MpoMessage = "Removing the override...";
        try
        {
            var results = await Task.Run(() => engine.RemoveMpoOverrides());
            int ok = results.Count(r => r.Ok);
            var failed = results.Where(r => !r.Ok).ToList();
            MpoMessage = ok == results.Count
                ? "Removed. Restart (or sign out) for the compositor to pick up the default."
                : $"Removed {ok} of {results.Count}. " +
                  string.Join("; ", failed.Select(f => $"{f.Tweak.Info.Title}: {f.Error}"));
            if (results.Any(r => r.Ok)) _main.ForceRestartNeeded();
            await _main.RefreshAllAsync();
            RefreshMpo();
        }
        catch (Exception ex)
        {
            MpoMessage = "Could not remove it: " + ex.Message;
            Log.Error("MPO removal failed: " + ex);
        }
        finally
        {
            Busy = false;
            RemoveMpoCommand.Refresh();
        }
    }

    public ObservableCollection<InfoLine> Lines { get; } = new();
    public ObservableCollection<string> Warnings { get; } = new();
    public ObservableCollection<InfoLine> Counts { get; } = new();
    public ObservableCollection<InfoLine> BenchLines { get; } = new();
    public bool HasWarnings => Warnings.Count > 0;

    private string _identityLine = "";
    private string _statusLine = "";

    /// <summary>
    /// What this PC is, on one line, for the collapsed "what Stutter Guard read" header. A closed
    /// disclosure whose header only repeats its own title tells a first-run user nothing; this keeps
    /// the OS, CPU and graphics card visible while the other ten rows stay shut.
    /// </summary>
    public string IdentityLine
    {
        get => _identityLine;
        private set => Set(ref _identityLine, value);
    }

    /// <summary>
    /// The verdict in one sentence: is this PC tuned, to which tier, and is anything waiting. The page
    /// used to answer that with five counts in a table near the bottom.
    /// </summary>
    public string StatusLine
    {
        get => _statusLine;
        private set => Set(ref _statusLine, value);
    }

    public bool HasStatusLine => _statusLine.Length > 0;

    public string BenchStatus
    {
        get => _benchStatus;
        private set => Set(ref _benchStatus, value);
    }

    public bool HasBench
    {
        get => _hasBench;
        private set
        {
            if (Set(ref _hasBench, value)) ForgetBenchmarkCommand.Refresh();
        }
    }

    public bool RunningBench
    {
        get => _runningBench;
        private set
        {
            if (!Set(ref _runningBench, value)) return;
            RunBenchmarkCommand.Refresh();
            CancelBenchmarkCommand.Refresh();
            ForgetBenchmarkCommand.Refresh();
        }
    }

    public double BenchProgress { get => _benchProgress; private set => Set(ref _benchProgress, value); }
    public string BenchProgressText { get => _benchProgressText; private set => Set(ref _benchProgressText, value); }

    public RelayCommand SaveReportCommand { get; }
    public RelayCommand RescanCommand { get; }
    public RelayCommand RunBenchmarkCommand { get; }
    public RelayCommand CancelBenchmarkCommand { get; }
    public RelayCommand ForgetBenchmarkCommand { get; }
    public RelayCommand SubmitReportCommand { get; }
    public RelayCommand SendFeedbackCommand { get; }
    public RelayCommand ReportBugCommand { get; }

    public void Load(SystemProfile p)
    {
        Lines.Clear();
        Lines.Add(new InfoLine("Windows", p.Windows.Display));
        if (!string.IsNullOrWhiteSpace(p.Manufacturer + p.Model)) Lines.Add(new InfoLine("Machine", $"{p.Manufacturer} {p.Model}".Trim()));
        Lines.Add(new InfoLine("Form factor", p.FormFactor.ToString()));
        Lines.Add(new InfoLine("CPU", p.CpuName));
        Lines.Add(new InfoLine("CPU layout", p.CpuKind));
        Lines.Add(new InfoLine("Topology", p.Cpu.Describe()));
        foreach (var g in p.Gpus)
            Lines.Add(new InfoLine("GPU", $"{g.Label}, driver {g.DriverVersion}"));
        Lines.Add(new InfoLine("Security", p.Security.Display));
        if (p.TimerResolution is { } tr) Lines.Add(new InfoLine("Timer now", $"{tr.Current / 10000.0:0.000} ms"));
        Lines.Add(new InfoLine("WHEA errors", p.WheaErrors14Days is null ? "unknown" : $"{p.WheaErrors14Days} in 14 days"));
        Lines.Add(new InfoLine("Process Lasso", p.Software.ProcessLasso ? "installed" : "not found"));

        // The same facts, condensed to one line, so the table can start closed.
        var parts = new List<string> { p.Windows.Display, p.CpuName };
        parts.AddRange(p.Gpus.Select(g => g.Label));
        IdentityLine = string.Join(" \u00B7 ", parts.Where(s => !string.IsNullOrWhiteSpace(s)));

        Warnings.Clear();
        foreach (var w in p.Warnings) Warnings.Add(w);
        OnPropertyChanged(nameof(HasWarnings));
        LoadBench();
        RefreshDrift();
        RefreshMpo();
    }

    public void LoadBench()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        var bench = engine.Bench;
        var plan = engine.Plan;
        BenchLines.Clear();
        if (bench is null)
        {
            BenchStatus = $"Not run yet. Takes about {CoreBenchmark.Estimate(engine.Profile.Cpu, InterruptOptionsViewModel.Samples, InterruptOptionsViewModel.IdleSeconds).TotalMinutes:0} minutes and changes nothing.";
            HasBench = false;
        }
        else
        {
            BenchStatus = "Saved: " + bench.Summary + ".";
            foreach (var c in bench.Cores.OrderBy(c => c.Cpu))
                BenchLines.Add(new InfoLine("CPU " + c.Cpu,
                    string.Format(CultureInfo.CurrentCulture, "wake-up late by {0:0.0} \u00B5s median, {1:0.0} \u00B5s p95, {2:0} \u00B5s max \u00B7 workload {3:0.0} ms \u00B7 Windows rank {4} \u00B7 idle {5:0} interrupts/s{6}",
                        c.WakeMedianUs, c.WakeP95Us > 0 ? c.WakeP95Us : c.WakeP99Us, c.WakeMaxUs, c.SpeedMs, c.SchedulingClass, c.InterruptsPerSec,
                        plan.ReservedCpus.Contains(c.Cpu) ? " \u00B7 kept free" : c.InterruptsPerSec > 1000 ? " (mostly devices pinned there now; not scored)" : "")));
            HasBench = true;
        }
    }

    private void ReportBench(string text, double fraction) => _main.Ui.Post(() =>
    {
        BenchProgressText = text;
        BenchProgress = Math.Clamp(fraction, 0, 1) * 100;
    });

    private async Task RunBenchmarkAsync()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        if (!_main.Ui.Confirm("Core benchmark",
                $"The benchmark takes about {CoreBenchmark.Estimate(engine.Profile.Cpu, InterruptOptionsViewModel.Samples, InterruptOptionsViewModel.IdleSeconds).TotalMinutes:0} minutes and changes nothing.\n\n" +
                "Close games, browsers and monitoring apps, then leave the PC alone until it finishes (the first 30 seconds measure the idle load).\n\nStart now?"))
            return;

        _cts = new CancellationTokenSource();
        RunningBench = true;
        _main.SetGlobalBusy(true);
        Message = "";
        try
        {
            var result = await Task.Run(() => CoreBenchmark.Run(engine.Profile.Cpu, engine.Profile.CpuSets, InterruptOptionsViewModel.Samples, InterruptOptionsViewModel.IdleSeconds, ReportBench, _cts.Token));
            engine.SetBench(result);
            _main.ReloadPages();
            Message = "Core benchmark saved. The Interrupts plan now uses it; click 'Save scan report' to include the per-core measurements.";
        }
        catch (OperationCanceledException)
        {
            Message = "Benchmark cancelled. Nothing was saved.";
        }
        catch (Exception ex)
        {
            Message = ex.Message;
        }
        finally
        {
            RunningBench = false;
            _main.SetGlobalBusy(false);
            BenchProgressText = "";
            BenchProgress = 0;
        }
    }

    private void ForgetBenchmark()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        if (!_main.Ui.Confirm("Forget the benchmark", "Go back to the estimated core order? Nothing on the PC changes.")) return;
        engine.SetBench(null);
        _main.ReloadPages();
    }

    public void UpdateCounts(IEnumerable<TweakRowViewModel> rows)
    {
        var list = rows.ToList();
        Counts.Clear();
        Counts.Add(new InfoLine("Applied", list.Count(r => r.Status == TweakStatus.Applied).ToString()));
        Counts.Add(new InfoLine("Pending restart", list.Count(r => r.Status == TweakStatus.PendingReboot).ToString()));
        Counts.Add(new InfoLine("Drifted", list.Count(r => r.Status == TweakStatus.Drifted).ToString()));
        Counts.Add(new InfoLine("Not applied", list.Count(r => r.Status == TweakStatus.NotApplied).ToString()));
        Counts.Add(new InfoLine("Failed", list.Count(r => r.Status == TweakStatus.Failed).ToString()));

        int applied = list.Count(r => r.Status == TweakStatus.Applied);
        int pending = list.Count(r => r.Status == TweakStatus.PendingReboot);
        int drifted = list.Count(r => r.Status == TweakStatus.Drifted);
        int failed = list.Count(r => r.Status == TweakStatus.Failed);
        int waiting = list.Count(r => r.Status == TweakStatus.NotApplied);

        // Tiers are per tab now, so the headline names one only when every tab agrees. Otherwise it
        // says so and stops: listing five tiers in the first sentence would bury the numbers after it.
        var options = _main.Engine?.Options;
        string[] tabs = { "Power", "Interrupts", "Network", "GPU", "Background" };
        var tiers = tabs.Select(t => options?.PresetFor(t) ?? TweakPreset.Safe).Distinct().ToList();
        string tierText = tiers.Count == 1
            ? "Tuned to " + TweakPresetSelector.Label(tiers[0])
            : $"{tiers.Count} different tiers across {tabs.Length} tabs";

        var line = new List<string> { $"{tierText}: {applied} of {list.Count} tweaks applied" };

        // What needs the user, if anything, in the order it matters.
        if (pending > 0) line.Add($"{pending} waiting on a restart");
        if (drifted > 0) line.Add($"{drifted} reset by an update and needing re-applying");
        if (failed > 0) line.Add($"{failed} failed");
        if (drifted == 0 && failed == 0 && pending == 0 && waiting > 0) line.Add($"{waiting} never applied");

        StatusLine = string.Join(", ", line) + ".";
        OnPropertyChanged(nameof(HasStatusLine));
    }

    private void SaveReport()
    {
        if (_main.Engine is null) return;
        try
        {
            string file = ScanReport.Write(_main.Engine);
            Message = "Saved " + file;
            _main.Ui.Open(file);
        }
        catch (Exception ex)
        {
            Message = "Couldn't save the report: " + ex.Message;
        }
    }

    /// <summary>
    /// The address an upload goes to, or null when there is none and none was supplied.
    /// <para>
    /// Nothing is compiled in. Two webhook URLs used to be, a public-repository scanner found them on
    /// 2026-11-15, and Discord deleted both permanently - so the address is asked for once and kept on this
    /// machine. Cancelling is not an error: the caller falls back to saving the report to a file, which is
    /// the same information without the upload.
    /// </para>
    /// </summary>
    private string? AskForDestination(string what, string metadataKey, bool feedback)
    {
        var engine = _main.Engine;
        if (engine is null) return null;
        // 1. what this machine was told, 2. what this build was given, 3. ask.
        string? local = feedback && !string.IsNullOrWhiteSpace(engine.Options.FeedbackWebhookUrl)
            ? engine.Options.FeedbackWebhookUrl
            : engine.Options.ReportWebhookUrl;
        if (TelemetryClient.ResolveDestination(local, metadataKey) is { } known) return known;

        string? entered = _main.Ui.Prompt("Where should " + what + " go?",
            "This build has no reporting address configured, so nothing can be uploaded yet.\n\n" +
            "Paste an https address to send it to your own channel - a Discord webhook URL works. " +
            "Press Cancel and it is saved to a file on this PC instead; nothing is uploaded either way.",
            "");
        if (TelemetryClient.NormaliseDestination(entered) is { } chosen)
        {
            engine.SetOptions(engine.Options.With(o => o.ReportWebhookUrl = chosen));
            return chosen;
        }
        if (!string.IsNullOrWhiteSpace(entered))
            _main.Ui.Inform("That address can't be used",
                "\"" + entered.Trim() + "\" is not an https address with a host, so nothing was sent.");
        return null;
    }

    private async Task SubmitReportAsync()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        if (AskForDestination("the hardware report", TelemetryClient.ReportMetadataKey, feedback: false) is not { } destination)
        {
            SaveReport();
            Message = "Not uploaded: no reporting address is set. Saved a copy instead.";
            return;
        }
        // Build the payload first, then show it in full. Whatever the user approves here is the exact
        // object that gets posted, so the preview cannot drift from what is actually sent.
        var payload = TelemetryClient.BuildDataReportPayload(engine, destination);
        if (!_main.Ui.Review("Review the hardware report before sending",
            "This is everything that will be sent to the developer, in full. Nothing is sent until you press Send.",
            TelemetryClient.Preview(payload)))
            return;

        Message = "Submitting hardware report...";
        _main.SetGlobalBusy(true);
        try
        {
            var (ok, msg) = await TelemetryClient.SendDataReportAsync(payload, destination);
            Message = msg;
            if (ok) _main.Ui.Inform("Report Submitted", msg);
            else _main.Ui.Inform("Submission Failed", msg);
        }
        finally
        {
            _main.SetGlobalBusy(false);
        }
    }

    private async Task SendFeedbackAsync()
    {
        var engine = _main.Engine;
        if (engine is null) return;

        // Asked before the message is written, not after: being told there is nowhere to send a paragraph
        // you have just typed is worse than being told first.
        if (AskForDestination("your feedback", TelemetryClient.FeedbackMetadataKey, feedback: true) is not { } destination)
        {
            _main.Ui.Inform("Nothing was sent",
                "No reporting address is set, so feedback cannot be uploaded. The hardware report can still be saved " +
                "with Save scan report on Home, and issues can be reported at github.com/Kareem-Shabaka/stutter-guard/issues.");
            return;
        }

        string? text = _main.Ui.Prompt(
            "Send Feedback / Report an Issue",
            "Share your feedback, game results, feature ideas, or report a bug. Your hardware scan report is included automatically so the developer can optimize for your rig:\n\n(Optional: you may also include your Discord tag or email if you want a response)",
            "");

        if (string.IsNullOrWhiteSpace(text)) return;

        // Same rule as the hardware report: build once, show it, send exactly what was shown.
        var payload = TelemetryClient.BuildFeedbackPayload(engine, text, destination);
        if (!_main.Ui.Review("Review your feedback before sending",
            "This is everything that will be sent, in full, including your message and any attached files. Nothing is sent until you press Send.",
            TelemetryClient.Preview(payload)))
            return;

        Message = "Sending feedback...";
        _main.SetGlobalBusy(true);
        try
        {
            var (ok, msg) = await TelemetryClient.SendFeedbackAsync(payload, destination);
            Message = msg;
            if (ok) _main.Ui.Inform("Feedback Sent", msg);
            else _main.Ui.Inform("Submission Failed", msg);
        }
        finally
        {
            _main.SetGlobalBusy(false);
        }
    }
}

/// <summary>A module screen: the tweak rows with apply / revert, plus an optional options panel.</summary>
public class ModulePageViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    private readonly string _module;

    /// <summary>
    /// The cost tier used when a row first decides its tick. Held here, not read from Options on every
    /// row, so a rebuild can tell whether the preset changed (see Load).
    /// </summary>
    private TweakPreset _preset = TweakPreset.Safe;

    /// <summary>
    /// True when the checkbox list belongs above the page's own options and reference cards.
    /// Interrupts is the page where the rows are the job: three cards of reference sat above its
    /// list, so the list began below the fold while the action bar stayed on screen.
    /// </summary>
    private readonly bool _rowsFirst;

    public ModulePageViewModel(MainViewModel main, string module, string title, string icon, string description,
        TweakPreset preset = TweakPreset.Safe, bool rowsFirst = false)
        : base(title, icon)
    {
        _main = main;
        _module = module;
        _preset = preset;
        _rowsFirst = rowsFirst;
        Description = description;
        ApplySelectedCommand = new RelayCommand(() => _ = ApplySelectedAsync(), () => !Busy);
        RevertSelectedCommand = new RelayCommand(() => _ = RevertSelectedAsync(), () => !Busy);
        SelectAllCommand = new RelayCommand(() => { foreach (var r in Rows) if (r.IsApplicable) r.IsSelected = true; });
        SelectNoneCommand = new RelayCommand(() => { foreach (var r in Rows) r.IsSelected = false; });
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        RevertRowCommand = new RelayCommand(p => { if (p is TweakRowViewModel r) _ = RevertAsync(new[] { r }); });
        Presets = Enum.GetValues<TweakPreset>()
            .Select(x => new Choice<TweakPreset>(x, TweakPresetSelector.Label(x), TweakPresetSelector.Description(x)))
            .ToList();
        SetPresetCommand = new RelayCommand(() => _ = ApplyPreset());
    }

    public string Module => _module;

    /// <summary>
    /// This tab's tier, in the navigation rail. Each tab now chooses its own, so the rail has to say
    /// which is which: otherwise the only way to know what Power is set to is to go and look at Power,
    /// and a user comparing two tabs has to hold one of them in their head.
    /// </summary>
    public override string ScopeBadge => TweakPresetSelector.ShortLabel(_preset);

    /// <summary>
    /// One sentence stating what the tier control above it affects. Named explicitly because the same
    /// control appears on every tab and used to mean "all of them".
    /// </summary>
    public string ScopeSentence =>
        _main.Engine is null
            ? $"Applies to {_module} only."
            : OtherTabsAgree()
                ? $"Applies to {_module} only. Every other tab is on the same tier, so this is effectively the whole app."
                : $"Applies to {_module} only. Other tabs keep their own tier - the rail shows each one.";

    private bool OtherTabsAgree()
    {
        var options = _main.Engine?.Options;
        if (options is null) return true;
        return _main.Pages.OfType<ModulePageViewModel>()
            .Select(p => options.PresetFor(p.Module))
            .Distinct().Count() == 1;
    }
    public string Description { get; }

    /// <summary>
    /// Which of the two body rows each part occupies. Bound to Grid.Row, so the order is data and
    /// there is still one rendering path rather than a second copy of the template.
    /// </summary>
    public int RowsRow => _rowsFirst ? 0 : 1;

    public int OptionsRow => _rowsFirst ? 1 : 0;

    /// <summary>Group headers and rows, in order.</summary>
    public ObservableCollection<object> Items { get; } = new();
    public List<TweakRowViewModel> Rows { get; } = new();

    /// <summary>
    /// What the template lists: the same objects as <see cref="Items"/> while the filter is off, and
    /// <see cref="Items"/> minus the rows that need nothing while it is on. A group header survives only
    /// when a row beneath it survives, so no empty section header is left behind.
    /// <para>
    /// Strictly presentation. <see cref="Rows"/>, the ticks, <see cref="SelectionSummary"/> and every
    /// apply/revert plan read the full list either way, so hiding a row can never change what a button
    /// does or lose a selection.
    /// </para>
    /// </summary>
    public ObservableCollection<object> VisibleItems { get; } = new();

    private bool _showNeedsAttentionOnly;

    /// <summary>
    /// When true the list shows only the rows that still need something doing: not applied, drifted,
    /// failed or not effective. View-only and never persisted, so it cannot change what a saved options
    /// file means. Off by default, which is the whole list, exactly as before.
    /// </summary>
    public bool ShowNeedsAttentionOnly
    {
        get => _showNeedsAttentionOnly;
        set
        {
            if (!Set(ref _showNeedsAttentionOnly, value)) return;
            RebuildVisibleItems();
        }
    }

    /// <summary>
    /// True when this row still asks something of the user. Pending restart and applied are deliberately
    /// excluded: the first is already done and waiting on a reboot, the second is what the filter hides.
    /// </summary>
    private static bool NeedsAttention(TweakRowViewModel row) =>
        row.NeedsWork || row.Status == TweakStatus.NotEffective;

    /// <summary>How many rows need attention right now. Read live, so a status refresh is reflected.</summary>
    public int NeedsAttentionCount => Rows.Count(NeedsAttention);

    /// <summary>True when the filter is on and nothing matches, so the template can say so.</summary>
    public bool HasAttentionEmptyState => _showNeedsAttentionOnly && NeedsAttentionCount == 0;

    /// <summary>The two labels the toggle switches between, each with the count behind it.</summary>
    public string FilterSummary => _showNeedsAttentionOnly
        ? $"Needs attention ({NeedsAttentionCount} of {Rows.Count})"
        : $"Everything ({Rows.Count})";

    /// <summary>
    /// Rebuilds <see cref="VisibleItems"/> from <see cref="Items"/>. Called after a rebuild of the list,
    /// on every toggle, and after a status refresh, because a row that was just applied is no longer
    /// something the filter should show.
    /// </summary>
    private void RebuildVisibleItems()
    {
        VisibleItems.Clear();
        GroupHeaderViewModel? pendingHeader = null;
        foreach (var item in Items)
        {
            if (item is GroupHeaderViewModel header)
            {
                if (!_showNeedsAttentionOnly) VisibleItems.Add(header);
                else pendingHeader = header;
                continue;
            }
            if (_showNeedsAttentionOnly && item is TweakRowViewModel row && !NeedsAttention(row)) continue;
            if (pendingHeader is not null)
            {
                VisibleItems.Add(pendingHeader);
                pendingHeader = null;
            }
            VisibleItems.Add(item);
        }
        OnPropertyChanged(nameof(NeedsAttentionCount));
        OnPropertyChanged(nameof(HasAttentionEmptyState));
        OnPropertyChanged(nameof(FilterSummary));
    }

    private object? _optionsPanel;

    public object? OptionsPanel
    {
        get => _optionsPanel;
        set
        {
            if (Set(ref _optionsPanel, value)) OnPropertyChanged(nameof(HasOptions));
        }
    }

    public bool HasOptions => _optionsPanel is not null;

    /// <summary>
    /// The cost tier this page ticks by. Changed by the preset picker in the page header;
    /// <see cref="Load"/> re-resolves every tick when it differs from the preset the ticks were made under.
    /// </summary>
    public TweakPreset Preset
    {
        get => _preset;
        set => Set(ref _preset, value);
    }

    /// <summary>The cost tiers this page can tick by.</summary>
    public List<Choice<TweakPreset>> Presets { get; }

    /// <summary>The tier as the picker shows it; null until the first Load.</summary>
    public Choice<TweakPreset>? PresetChoice
    {
        get => _presetChoice;
        set
        {
            if (!Set(ref _presetChoice, value)) return;
            OnPropertyChanged(nameof(PresetDescription));

            // Picking a tier reticks the list immediately, so what a preset covers is visible before it
            // is applied. This is a preview: nothing on the PC changes until "Apply this preset" (which
            // also puts back what the new tier leaves out) or "Apply selected" is pressed.
            if (!_loading && value is not null && Rows.Count > 0)
            {
                foreach (var r in Rows) r.SetPreset(value.Value);
                RecomputeSelectionSummary();
            }
        }
    }

    private Choice<TweakPreset>? _presetChoice;

    /// <summary>True while Load is rebuilding the list, so the picker setter does not retick stale rows.</summary>
    private bool _loading;

    public string PresetDescription => _presetChoice?.Description ?? "";

    /// <summary>
    /// What pressing <c>Apply selected</c> would actually do, computed from the rows as they stand.
    /// A preset changes which rows are ticked, but a tick on a row that is already applied does nothing  - 
    /// so the counts, not the ticks, are the honest answer to "what will be used".
    /// </summary>
    private string _selectionSummary = "";

    public string SelectionSummary
    {
        get => _selectionSummary;
        private set
        {
            if (Set(ref _selectionSummary, value)) OnPropertyChanged(nameof(HasSelectionSummary));
        }
    }

    public bool HasSelectionSummary => _selectionSummary.Length > 0;

    /// <summary>The first few titles that will be applied, so the picker has a visible consequence.</summary>
    private string _selectionPreview = "";

    public string SelectionPreview
    {
        get => _selectionPreview;
        private set
        {
            if (Set(ref _selectionPreview, value)) OnPropertyChanged(nameof(HasSelectionPreview));
        }
    }

    public bool HasSelectionPreview => _selectionPreview.Length > 0;

    /// <summary>
    /// Recomputes the preview. Status-first, because a tick alone cannot say whether anything will happen:
    /// an already-applied row can be ticked and do nothing, and an unticked row can be unticked for four
    /// different reasons.
    /// </summary>
    public void RecomputeSelectionSummary()
    {
        if (Rows.Count == 0) { SelectionSummary = ""; SelectionPreview = ""; return; }

        var facts = Rows.Select(r => new RowFacts(
            r.Info.Id, r.Title, r.IsSelected, r.IsApplicable, r.Info.DefaultSelected,
            r.Info.CostClass, r.Info.Evidence, r.Status));

        // The tier the picker shows, which is what the list is ticked for. The saved option can lag it
        // until "Apply this preset" commits the choice.
        var shown = _presetChoice?.Value ?? _preset;
        var counts = DpcTweaker.Core.Model.SelectionSummary.Compute(shown, facts);
        SelectionSummary = DpcTweaker.Core.Model.SelectionSummary.Describe(shown, counts);
        SelectionPreview = DpcTweaker.Core.Model.SelectionSummary.Preview(counts);
    }
    public RelayCommand SetPresetCommand { get; }

    /// <summary>
    /// The rows a preset switch on this tab may act on: this tab's own. Internal so the self-test can
    /// assert the scope without pressing the button, which would apply and revert real tweaks.
    /// </summary>
    internal IReadOnlyList<TweakRowViewModel> PresetRows() => Rows.ToList();

    /// <summary>
    /// Makes the machine match the chosen preset: applies what the preset includes and is still needed,
    /// and puts back what it leaves out. A preset is therefore a declared desired state, which is what lets
    /// a user go from Everything back to Safe and actually undo the costly tweaks.
    /// <para>
    /// Nothing changes on the PC without an explicit confirmation that states both counts, and every
    /// reverted value comes from the journal, so the whole switch is undoable in the usual way.
    /// </para>
    /// </summary>
    private async Task ApplyPreset()
    {
        var engine = _main.Engine;
        if (engine is null || PresetChoice is null) return;
        var chosen = PresetChoice.Value;

        // Record the choice and retick first: that is free, and it shows the new tier immediately.
        bool changed = engine.Options.PresetFor(_module) != chosen;
        if (changed) engine.SetOptions(engine.Options.With(o => o.SetPresetFor(_module, chosen)));
        // The rail badge is the only place the change is visible without leaving this tab.
        OnPropertyChanged(nameof(ScopeBadge));
        OnPropertyChanged(nameof(ScopeSentence));
        _main.ReloadPages(carryTicks: false);

        // This tab's rows only. A tier belongs to one tab - ScopeSentence above says so, and the rail
        // shows each tab's own - so the old sweep over every page's rows made "Use this preset" on
        // Network plan reverts for GPU, Power, Interrupts and Background, undoing costly tweaks on
        // tabs the user never touched. Background is safe to read here: its Load() fills Rows with all
        // three of its own sections (startup tasks, services, scheduled tasks) and nothing else.
        var rows = PresetRows().ToList();
        var facts = rows
            .Select(r => new RowFacts(r.Info.Id, r.Title, r.IsSelected, r.IsApplicable,
                r.Info.DefaultSelected, r.Info.CostClass, r.Info.Evidence, r.Status))
            .ToList();
        var plan = PresetTransition.Plan(chosen, facts);

        var byId = rows.ToDictionary(r => r.Info.Id);

        bool HasHistory(string id) =>
            engine.Journal.IsApplied(id) || engine.Journal.OriginalsFor(id).Count > 0;

        // Narrow the plan to what can actually change. A tweak whose value was already like this
        // before the app touched it has nothing recorded to restore, so counting it as a revert
        // would overstate the switch and make the app claim work it cannot do.
        var effective = new TransitionPlan(
            plan.ToApply.Where(byId.ContainsKey).ToList(),
            plan.ToRevert.Where(byId.ContainsKey).Where(HasHistory).ToList());

        // Say so when there is nothing to do. Silently returning after a button press reads as a
        // broken button, and the transition already knows how to explain it.
        if (effective.IsNoOp)
        {
            Message = PresetTransition.Describe(chosen, effective, _module);
            return;
        }

        if (!_main.Ui.Confirm("Use this preset", PresetTransition.Describe(chosen, effective, _module))) return;

        var toApply = effective.ToApply.Select(id => byId[id].Tweak).ToList();
        var toRevert = effective.ToRevert.Select(id => byId[id].Tweak).ToList();

        SetBusy(true);
        try
        {
            // Before ANY change. The reverts below are changes too: asking for a restore point
            // only when there is something to apply left a switch that could revert first and then
            // stop, with no restore point and no way back.
            if (!await _main.EnsureRestorePointAsync()) return;

            // Reverts first, so the applies that follow are not competing with values being undone.
            int putBack = 0, reverted = 0;
            if (toRevert.Count > 0)
            {
                var rv = await Task.Run(() => engine.Revert(toRevert));
                reverted = rv.Count;
                putBack = rv.Count(r => r.Ok);
            }

            if (toApply.Count > 0)
            {
                var ap = await Task.Run(() => engine.Apply(toApply));
                int ok = ap.Count(r => r.Ok);
                Message = $"Applied {ok} of {ap.Count}." +
                          (reverted > 0 ? $" Put back {putBack} of {reverted}." : "");
                if (ap.Any(r => r.Ok && r.Tweak.Info.NeedsReboot)) _main.ForceRestartNeeded();
            }
            else if (reverted > 0)
            {
                Message = $"Put back {putBack} of {reverted}.";
            }
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshAsync();
    }
    public RelayCommand ApplySelectedCommand { get; }
    public RelayCommand RevertSelectedCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand RevertRowCommand { get; }

    /// <summary>
    /// Rebuilds the rows. A tick is carried over from the previous list only while the preset has not
    /// changed: TweakRowViewModel freezes its decision once a tick is carried in, so carrying them
    /// across a preset change would make the picker look like it did nothing. On a change every row
    /// re-decides from the new preset, and rows the preset now skips are explicitly unticked.
    /// </summary>
    /// <param name="carryTicks">
    /// False forces every row to re-decide. Used when the preset changed, because a carried tick
    /// freezes the row's decision and would make the preset picker look inert.
    /// </param>
    public void Load(TweakEngine engine, bool carryTicks = true)
    {
        // This tab's own tier: a choice made on Power must not rewrite Interrupts.
        var incoming = engine.Options.PresetFor(_module);
        bool presetChanged = incoming != _preset || !carryTicks;
        OnPropertyChanged(nameof(ScopeBadge));
        OnPropertyChanged(nameof(ScopeSentence));
        _loading = true;
        try
        {
            PresetChoice = Presets.FirstOrDefault(x => x.Value == incoming);
            _preset = incoming;
        }
        finally
        {
            _loading = false;
        }

        var previous = Rows.ToDictionary(r => r.Info.Id, r => r.IsSelected);
        Items.Clear();
        Rows.Clear();

        // Safe-recommended first inside every section. Ordering stays within a group so the section
        // headers keep meaning: a GPU's tweaks stay under the GPU, but the free ones lead.
        // LINQ OrderBy is stable, so equal ranks keep the catalog's own order.
        var ordered = engine.InModule(_module)
            .GroupBy(t => t.Info.Group ?? "")
            .SelectMany(g => g.OrderBy(t => TweakPresetSelector.RecommendationRank(t.Info.CostClass, t.Info.Evidence)));

        string? group = null;
        foreach (var t in ordered)
        {
            if (!string.IsNullOrEmpty(t.Info.Group) && t.Info.Group != group)
            {
                group = t.Info.Group;
                Items.Add(new GroupHeaderViewModel(group));
            }
            // On a preset change, carry nothing: a carried tick freezes the row's decision, so the row
            // would keep its old state in both directions (never unticking an excluded row, and never
            // ticking a newly-included one). A preset change means "re-apply the preset", so every row
            // re-decides from scratch on its first status read.
            bool? carried = presetChanged
                ? null
                : (previous.TryGetValue(t.Info.Id, out bool sel) ? sel : null);
            var row = new TweakRowViewModel(t, incoming, carried);
            Rows.Add(row);
            Items.Add(row);
        }
        RebuildVisibleItems();
    }

    public override async Task RefreshAsync()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        var rows = Rows.ToList();
        var states = await Task.Run(() => rows.Select(r => (Row: r, State: engine.StateOf(r.Tweak))).ToList());
        _main.Ui.Post(() =>
        {
            foreach (var (row, state) in states) row.Update(state);
            // A row that was just applied needs nothing any more, so the filtered list has to follow
            // the status it is filtering on. The full list and the tick state are untouched.
            RebuildVisibleItems();
            _main.OnRowsUpdated();
        });
    }

    private async Task ApplySelectedAsync()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        // A tick now means "this preset includes it", so it cannot also mean "apply it again": an
        // applied value would be rewritten and re-journalled for no change. Apply works from the tick
        // AND the status, which is the same precedence the summary and the preset switch use.
        var ticked = Rows.Where(r => r.IsSelected && r.IsApplicable).ToList();
        if (ticked.Count == 0) { Message = "Nothing selected."; return; }

        var selected = ticked.Where(r => r.NeedsWork).ToList();
        if (selected.Count == 0)
        {
            Message = $"Nothing to apply: all {ticked.Count} ticked tweak(s) are already on this PC.";
            return;
        }
        if (!await _main.EnsureRestorePointAsync()) return;

        SetBusy(true);
        Message = $"Applying {selected.Count}...";
        try
        {
            var results = await Task.Run(() => engine.Apply(selected.Select(r => r.Tweak)));
            int ok = results.Count(r => r.Ok);
            var failed = results.Where(r => !r.Ok).ToList();
            foreach (var r in selected.Where(r => results.Any(x => x.Ok && ReferenceEquals(x.Tweak, r.Tweak)))) r.MarkDone();
            Message = $"Applied {ok} of {results.Count}." +
                      (failed.Count > 0 ? " Failed: " + string.Join("; ", failed.Select(f => $"{f.Tweak.Info.Title}: {f.Error}")) : "") +
                      (engine.LastFinishErrors.Count > 0 ? " " + string.Join(" ", engine.LastFinishErrors) : "");
            if (engine.LastFinishErrors.Count > 0) _main.ForceRestartNeeded();
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshAsync();
    }

    private Task RevertSelectedAsync() =>
        RevertAsync(Rows.Where(r => r.IsSelected).ToList());

    private async Task RevertAsync(IReadOnlyList<TweakRowViewModel> rows)
    {
        var engine = _main.Engine;
        if (engine is null || rows.Count == 0) return;
        var withHistory = rows.Where(r => engine.Journal.IsApplied(r.Info.Id) || engine.Journal.OriginalsFor(r.Info.Id).Count > 0).ToList();
        if (withHistory.Count == 0)
        {
            Message = "Nothing to revert: the app hasn't changed " + (rows.Count == 1 ? "this one." : "these.") +
                      " If a value was already like this before the app, it stays.";
            return;
        }
        if (!_main.Ui.Confirm("Revert", $"Put back the previous values of {withHistory.Count} tweak(s)?")) return;

        SetBusy(true);
        Message = $"Reverting {withHistory.Count}...";
        try
        {
            var results = await Task.Run(() => engine.Revert(withHistory.Select(r => r.Tweak)));
            int ok = results.Count(r => r.Ok);
            var failed = results.Where(r => !r.Ok).ToList();
            Message = $"Reverted {ok} of {results.Count}." +
                      (failed.Count > 0 ? " Failed: " + string.Join("; ", failed.Select(f => $"{f.Tweak.Info.Title}: {f.Error}")) : "");
            if (results.Any(r => r.Ok && r.Tweak.Info.NeedsReboot)) _main.ForceRestartNeeded();
        }
        finally
        {
            SetBusy(false);
        }
        await RefreshAsync();
    }

    private void SetBusy(bool busy)
    {
        Busy = busy;
        ApplySelectedCommand.Refresh();
        RevertSelectedCommand.Refresh();
        _main.SetGlobalBusy(busy);
    }
}

public sealed class Choice<T>
{
    public Choice(T value, string label, string description = "")
    {
        Value = value;
        Label = label;
        Description = description;
    }

    public T Value { get; }
    public string Label { get; }
    public string Description { get; }

    public override string ToString() => Label;
}

/// <summary>Power screen options: plan path, C-state mode, plugged-in only vs battery too.</summary>
public sealed class PowerOptionsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private Choice<PlanTargetKind> _target;
    private Choice<PowerProfileKind> _profile;
    private Choice<CStateMode> _cstate;
    private bool _battery;
    private string _planDescription = "";

    public PowerOptionsViewModel(MainViewModel main, AppOptions o, SystemProfile p)
    {
        _main = main;
        // Named by what they do to core placement, not by the Windows plan they happen to use: the plan
        // name is an implementation detail, and "Balanced" alone reads like a power setting rather than a
        // decision about which cores a game runs on.
        Targets = new()
        {
            new(PlanTargetKind.TunedUltimate, "I manage core placement myself",
                "Uses the app's own copy of Ultimate Performance, with Windows core parking off so Windows cannot move a game between CCDs. " +
                "Games are held on the game cores by your own rules, so pair this with Process Lasso: without it, background work is free to sit on the interrupt CPUs. " +
                "Costs more idle power and heat than letting Windows decide."),
            new(PlanTargetKind.Balanced, "Let Windows place games",
                "Keeps Windows core parking, which AMD's 3D V-Cache driver and Intel Thread Director use to put a game on the right cores. " +
                "Needs Xbox Game Bar, and Game Bar misses some games. " +
                "Device interrupts are left to Windows on this path too, because Windows can park the cores the interrupt plan would pin them to. The CPU is left stock; only device power settings change."),
            new(PlanTargetKind.CurrentActive, "Tune whichever plan is active now",
                "For laptops: tune the plan your vendor tool switches to in performance mode, so you don't end up with two plans fighting each other."),
        };
        Profiles = new()
        {
            new(PowerProfileKind.Full, "Full tuning (CPU + devices)", "CPU idle, EPP, boost and minimum state, plus every device setting."),
            new(PowerProfileKind.DevicesOnly, "Device power settings only", "USB, PCIe, disk and Wi-Fi only; the CPU is left stock."),
        };
        CStates = new()
        {
            new(CStateMode.Light, "Light (C1 only)", "The desktop's setting. About 20 W more at idle."),
            new(CStateMode.Deep, "Deep (Windows stock)", "For before/after comparisons."),
            new(CStateMode.Off, "Off (tests only)", "Cores never rest. Much hotter."),
        };
        _target = Targets.First(t => t.Value == o.PlanTarget);
        _profile = Profiles.First(t => t.Value == o.PowerProfile);
        _cstate = CStates.First(t => t.Value == o.CState);
        _battery = o.ApplyOnBattery;
        IsLaptop = p.IsLaptop;
        ParkingCpu = p.ParkingDependentCpu;
        ApplyOptionsCommand = new RelayCommand(ApplyOptions);
    }

    public List<Choice<PlanTargetKind>> Targets { get; }
    public List<Choice<PowerProfileKind>> Profiles { get; }
    public List<Choice<CStateMode>> CStates { get; }
    public bool IsLaptop { get; }
    public bool ParkingCpu { get; }

    public string ParkingQuestion => ParkingCpu
        ? "Two ways to keep a game on the right cores. This choice decides whether Windows core parking stays on."
        : "";

    public bool ShowParkingQuestion => ParkingCpu;

    public string BatteryWarning => IsLaptop
        ? "On a laptop, applying to battery too means shorter battery life and a hotter laptop on battery."
        : "On a desktop, battery values only matter on a UPS.";

    public Choice<PlanTargetKind> Target { get => _target; set => Set(ref _target, value); }
    public Choice<PowerProfileKind> Profile { get => _profile; set => Set(ref _profile, value); }
    public Choice<CStateMode> CState { get => _cstate; set => Set(ref _cstate, value); }
    public bool ApplyOnBattery { get => _battery; set => Set(ref _battery, value); }

    public string PlanDescription
    {
        get => _planDescription;
        set => Set(ref _planDescription, value);
    }

    public RelayCommand ApplyOptionsCommand { get; }

    private void ApplyOptions()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        engine.SetOptions(engine.Options.With(n =>
        {
            n.PlanTarget = Target.Value;
            n.PowerProfile = Profile.Value;
            n.CState = CState.Value;
            n.ApplyOnBattery = ApplyOnBattery;
        }));
        _main.ReloadPages();
    }
}

public sealed class TimerOptionsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private Choice<uint> _resolution;

    public TimerOptionsViewModel(MainViewModel main, AppOptions o)
    {
        _main = main;
        Resolutions = new()
        {
            new(5000, "0.500 ms", "The desktop's setting."),
            new(5070, "0.507 ms", "PC-Tuning measured tighter Sleep(1) timing at 0.507 ms on most of 30+ systems."),
            new(10000, "1.000 ms", "Gentler: what many apps already request."),
        };
        _resolution = Resolutions.FirstOrDefault(r => r.Value == o.TimerResolution) ?? Resolutions[0];
        ApplyOptionsCommand = new RelayCommand(ApplyOptions);
    }

    public List<Choice<uint>> Resolutions { get; }

    public Choice<uint> Resolution { get => _resolution; set => Set(ref _resolution, value); }

    public RelayCommand ApplyOptionsCommand { get; }

    public string Note =>
        "After changing the resolution, select the timer task and Apply again so the task gets the new value.";

    private void ApplyOptions()
    {
        var engine = _main.Engine;
        if (engine is null) return;
        engine.SetOptions(engine.Options.With(n => n.TimerResolution = Resolution.Value));
        _main.ReloadPages();
    }
}

public sealed class GpuSummaryViewModel
{
    public GpuSummaryViewModel(SystemProfile p)
    {
        foreach (var g in p.Gpus)
        {
            string scan = g.DriverKeyScan is null
                ? (g.Vendor == GpuVendor.Amd ? "driver check: " + (g.DriverScanError ?? "not run") : "")
                : $"driver check: {g.DriverKeyScan.Count(k => k.Value)} of {g.DriverKeyScan.Count} key names found in {Path.GetFileName(g.DriverFile)}";
            Lines.Add(new InfoLine(g.Label, $"{g.Vendor}, driver {g.DriverVersion}. {scan}".Trim()));
        }
        if (p.Gpus.Count == 0) Lines.Add(new InfoLine("GPU", "none found"));
        if (p.Gpus.Any(g => g.Vendor == GpuVendor.Nvidia))
            Lines.Add(new InfoLine("NVIDIA", "The NVIDIA experimental group arrives in a later milestone (M4)."));
    }

    public List<InfoLine> Lines { get; } = new();
}

public sealed class SafetyPageViewModel : PageViewModel
{
    private readonly MainViewModel _main;
    private bool _turnOnProtection = true;
    private string _journalText = "";
    private bool _degraded;
    private string _degradedText = "";
    private string _brokenCopy = "";

    public SafetyPageViewModel(MainViewModel main) : base("Safety", "\uE72E")
    {
        _main = main;
        RestorePointCommand = new RelayCommand(() => _ = CreateRestorePointAsync(), () => !Busy);
        OpenBackupsCommand = new RelayCommand(() => { Paths.EnsureDataDirs(); _main.Ui.Open(Paths.BackupsDir); });
        OpenDataCommand = new RelayCommand(() => { Paths.EnsureDataDirs(); _main.Ui.Open(Paths.DataDir); });
        RevertAllCommand = new RelayCommand(() => _ = RevertAllAsync(), () => !Busy);
        RecoverDegradedCommand = new RelayCommand(RecoverDegraded, () => Degraded && !Busy);
        HealDriftedCommand = new RelayCommand(() => _ = HealDriftedAsync(), () => !Busy && HasDrift);
    }

    /// <summary>True when journal.json couldn't be read at startup and is under protection.</summary>
    public bool Degraded
    {
        get => _degraded;
        private set { if (Set(ref _degraded, value)) RecoverDegradedCommand.Refresh(); }
    }

    public string DegradedText { get => _degradedText; private set => Set(ref _degradedText, value); }

    /// <summary>The .broken-* copy the app kept instead of overwriting the unreadable journal.</summary>
    public string BrokenCopy { get => _brokenCopy; private set => Set(ref _brokenCopy, value); }

    public RelayCommand RecoverDegradedCommand { get; }

    private int _driftCount;
    private string _driftText = "";

    /// <summary>How many applied tweaks a driver update or Windows Update has undone.</summary>
    public int DriftCount { get => _driftCount; private set { if (Set(ref _driftCount, value)) OnPropertyChanged(nameof(HasDrift)); } }
    public bool HasDrift => _driftCount > 0;
    public string DriftText { get => _driftText; private set => Set(ref _driftText, value); }
    public RelayCommand HealDriftedCommand { get; }

    public bool TurnOnProtection { get => _turnOnProtection; set => Set(ref _turnOnProtection, value); }

    public string JournalText
    {
        get => _journalText;
        private set => Set(ref _journalText, value);
    }

    public string DataFolder => Paths.DataDir;
    public string UndoScript => Paths.UndoAllScript;

    public RelayCommand RestorePointCommand { get; }
    public RelayCommand OpenBackupsCommand { get; }
    public RelayCommand OpenDataCommand { get; }
    public RelayCommand RevertAllCommand { get; }

    public override Task RefreshAsync()
    {
        var e = _main.Engine;
        if (e is null) return Task.CompletedTask;

        var driftedNow = e.DriftedTweaks();
        DriftCount = driftedNow.Count;
        DriftText = driftedNow.Count == 0
            ? ""
            : driftedNow.Count + " tweak(s) the app applied no longer match what it set: " +
              string.Join(", ", driftedNow.Take(4).Select(t => t.Info.Title)) +
              (driftedNow.Count > 4 ? ", and " + (driftedNow.Count - 4) + " more" : "") +
              ". A driver update, Windows Update or another tuning tool usually does this. Re-applying keeps the original " +
              "before-state in the journal, so every revert still works.";
        HealDriftedCommand.Refresh();

        Degraded = e.Journal.IsDegraded;
        if (Degraded)
        {
            BrokenCopy = FindBrokenCopy();
            DegradedText =
                "journal.json couldn't be read when the app started, so it is under protection: it will not be " +
                "overwritten, and undo-all.ps1 is left exactly as it was, because between them they are the only " +
                "record of what this PC had before." +
                (BrokenCopy.Length > 0 ? "\n\nThe unreadable file was kept as:\n" + BrokenCopy : "") +
                "\n\nPut that file back by hand to recover the recorded before-states, or press \"Start a fresh journal\" " +
                "to accept losing them. Nothing is deleted either way: undo-all.ps1 is archived before it is rewritten.";
            JournalText = "Journal locked (degraded). No new tweak can be applied until this is resolved.";
        }
        else
        {
            BrokenCopy = "";
            DegradedText = "";
            JournalText = $"{e.Journal.AppliedCount} tweak(s) applied by the app, {e.Journal.EntryCount} recorded previous value(s)." +
                          (e.SessionBackup is null ? "" : " This session's backups: " + e.SessionBackup.Folder);
        }
        return Task.CompletedTask;
    }

    /// <summary>Re-applies every drifted tweak. The original before-states stay in the journal.</summary>
    private async Task HealDriftedAsync()
    {
        var e = _main.Engine;
        if (e is null) return;
        var drifted = e.DriftedTweaks();
        if (drifted.Count == 0) { DriftCount = 0; return; }
        if (!_main.Ui.Confirm("Re-apply drifted tweaks",
                drifted.Count + " tweak(s) the app applied no longer match what it set. This usually means a driver update, " +
                "Windows Update or another tuning tool put them back.\n\n" +
                "Re-applying keeps the original before-state in the journal, so Revert selected and Revert everything still work.\n\n" +
                "Some of these need a restart to take effect. Continue?"))
            return;

        Busy = true;
        HealDriftedCommand.Refresh();
        Message = "Re-applying " + drifted.Count + " drifted tweak(s)...";
        try
        {
            var progress = new Progress<string>(s => Message = s);
            var results = await Task.Run(() => e.HealDrifted(progress));
            int ok = results.Count(r => r.Ok);
            var failed = results.Where(r => !r.Ok).ToList();
            Message = $"Re-applied {ok} of {results.Count}." +
                      (failed.Count > 0 ? " Failed: " + string.Join("; ", failed.Select(f => $"{f.Tweak.Info.Title}: {f.Error}")) : "") +
                      (e.LastFinishErrors.Count > 0 ? " " + string.Join(" ", e.LastFinishErrors) : "");
            if (results.Any(r => r.Ok && r.Tweak.Info.NeedsReboot)) _main.ForceRestartNeeded();
            if (e.LastFinishErrors.Count > 0) _main.ForceRestartNeeded();
            await _main.RefreshAllAsync();
        }
        catch (Exception ex)
        {
            Message = "Re-apply failed: " + ex.Message;
            Log.Error("HealDrifted failed: " + ex);
        }
        finally
        {
            Busy = false;
            HealDriftedCommand.Refresh();
        }
    }

    private static string FindBrokenCopy()
    {
        try
        {
            var files = Directory.GetFiles(Paths.DataDir, "journal.json*.broken-*");
            if (files.Length == 0) return "";
            return files.OrderByDescending(f => File.GetLastWriteTime(f)).First();
        }
        catch { return ""; }
    }

    /// <summary>
    /// Accepts the lost journal. The current undo-all.ps1 is archived first: after recovery it gets
    /// regenerated from the empty journal, and that script may still be the best copy around.
    /// </summary>
    private void RecoverDegraded()
    {
        var e = _main.Engine;
        if (e is null) return;
        if (!_main.Ui.Confirm("Start a fresh journal",
                "The recorded before-states in journal.json can no longer be read.\n\n" +
                "Starting fresh means this PC's earlier values can't be reverted from the journal any more. " +
                "The unreadable file" + (BrokenCopy.Length > 0 ? " (" + BrokenCopy + ")" : "") +
                " stays on disk, and undo-all.ps1 is archived before it is rewritten.\n\nContinue?"))
            return;

        try
        {
            if (File.Exists(Paths.UndoAllScript))
            {
                string archive = Path.Combine(Paths.DataDir,
                    "undo-all.ps1.before-recovery-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".ps1");
                File.Copy(Paths.UndoAllScript, archive, overwrite: true);
                Message = "Kept the old undo script as " + archive + ".";
            }
        }
        catch (Exception ex) { Log.Warn("Couldn't archive undo-all.ps1: " + ex.Message); }

        e.Journal.RecoverDegraded();
        e.Journal.Flush();
        Degraded = false;
        Message = "Journal recovered. Changes can be applied again.";
        _ = _main.RefreshAllAsync();
    }

    private async Task CreateRestorePointAsync()
    {
        Busy = true;
        RestorePointCommand.Refresh();
        Message = "Creating a restore point (up to a minute)...";
        var point = await Task.Run(() => RestorePoint.Create("Stutter Guard", TurnOnProtection, _main.Engine?.Journal));
        bool ok = point.Ok;
        string msg = point.Message;
        Message = ok
            ? "Restore point created." + (point.TurnedProtectionOn ? " System Protection was off; it was turned on and recorded, so Revert everything can put it back." : "")
            : "Restore point failed: " + msg;
        if (ok) _main.RestorePointDone = true;
        Busy = false;
        RestorePointCommand.Refresh();
    }

    private async Task RevertAllAsync()
    {
        var e = _main.Engine;
        if (e is null) return;
        if (!_main.Ui.Confirm("Revert everything",
                "Put back every value the app has ever changed, as recorded in the journal, and remove its tasks and files?"))
            return;
        Busy = true;
        Message = "Reverting everything...";
        var (restored, errors) = await Task.Run(() => e.RevertAll());
        Message = errors.Count == 0
            ? $"Done: {restored} value(s) restored. Restart Windows to finish."
            : $"{restored} restored, {errors.Count} failed: {string.Join("; ", errors)}. The journal was kept; undo-all.ps1 can retry.";
        if (restored > 0) _main.ForceRestartNeeded();   // nothing restored means nothing to restart for
        Busy = false;
        await _main.RefreshAllAsync();
        await RefreshAsync();
    }
}
/// <summary>
/// <summary>
/// One page for everything that runs on its own: startup tasks, services and scheduled tasks. One
/// page because a user looking for background activity should not have to guess which of three tabs
/// owns it, and one toolbar because the tier is a choice about the tab, not about a section.
/// </summary>
public sealed class BackgroundPageViewModel : ModulePageViewModel
{
    private readonly MainViewModel _main;

    public BackgroundPageViewModel(MainViewModel main, TweakPreset preset)
        : base(main, "Background", "Background", "\uE823",
               "Everything that runs on its own: what Stutter Guard installs and keeps running, what is already " +
               "running as a service, and what Windows fires on a schedule. One tier and one Apply cover all three.",
               preset)
    {
        _main = main;
        Startup = new ModulePageViewModel(main, "Boot tasks", "Startup tasks", "\uE823", "", preset);
        Services = new ModulePageViewModel(main, "Services", "Services", "\uE912", "", preset);
        Scheduled = new ModulePageViewModel(main, "Tasks", "Scheduled tasks", "\uE823", "", preset);
    }

    /// <summary>What this app installs itself, and keeps alive across reboots.</summary>
    public ModulePageViewModel Startup { get; }

    /// <summary>What is already running on this PC, and what stopping it would cost.</summary>
    public ModulePageViewModel Services { get; }

    /// <summary>Everything else that fires on its own schedule.</summary>
    public ModulePageViewModel Scheduled { get; }

    /// <summary>All three sections' rows, so one Apply covers the tab.</summary>
    public IEnumerable<TweakRowViewModel> AllRows =>
        Startup.Rows.Concat(Services.Rows).Concat(Scheduled.Rows);

    /// <summary>
    /// Rebuilds the three sections and then this page's own row list, so the toolbar's Apply, Revert,
    /// Select all and the per-tab tier act on the whole tab rather than on one section.
    /// </summary>
    public new void Load(TweakEngine engine, bool carryTicks = true)
    {
        base.Load(engine, carryTicks);
        Startup.Load(engine, carryTicks);
        Services.Load(engine, carryTicks);
        Scheduled.Load(engine, carryTicks);

        // The page's own Rows list is what the base toolbar operates on.
        Rows.Clear();
        foreach (var r in AllRows) Rows.Add(r);
    }

    public override Task RefreshAsync() =>
        Task.WhenAll(Startup.RefreshAsync(), Services.RefreshAsync(), Scheduled.RefreshAsync());
}

