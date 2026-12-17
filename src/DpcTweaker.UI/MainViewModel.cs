using System.Collections.ObjectModel;
using DpcTweaker.Core;
using DpcTweaker.Core.Detection;
using DpcTweaker.Core.Infra;
using DpcTweaker.Core.Interrupts;
using DpcTweaker.Core.Model;

namespace DpcTweaker.UI;

public sealed class MainViewModel : ObservableObject
{
    private PageViewModel? _selected;
    private bool _loading = true;
    private string _loadingText = "Scanning this PC...";
    private string _statusText = "";
    private bool _restartNeeded;
    /// <summary>Set when something other than a row state needs a restart (a failed adapter restart).</summary>
    private bool _restartForced;
    private int _driftedCount;
    private bool _globalBusy;
    private int _refreshing;

    public MainViewModel(IUiHost ui)
    {
        Ui = ui;
        Home = new HomePageViewModel(this);
        Power = new ModulePageViewModel(this, "Power", "Power plan", "\uE945",
            "The tuned power plan: light C-states, EPP 0, minimum state 100%, and USB / PCIe / disk power saving off. On AMD dual-CCD and Intel hybrid CPUs you choose between Windows parking (Balanced) and managing cores yourself (Ultimate).",
            Engine is null ? TweakPreset.Safe : Engine.Options.Preset);
        Gpu = new ModulePageViewModel(this, "GPU", "GPU", "\uE7F4",
            "Driver registry keys, each with its own checkbox. The app scans your installed driver file and greys out any key it never reads. A driver update removes these keys again.",
            Engine is null ? TweakPreset.Safe : Engine.Options.Preset);
        Interrupts = new ModulePageViewModel(this, "Interrupts", "Interrupts", "\uE950",
            "Every busy device gets its own core, away from the cores games use: the GPU first, then the USB controller with your mouse, your audio path, the network adapter (its receive queues on the same cores), then the other USB controllers. Plus MSI mode for devices still on a shared IRQ line. Takes effect after a restart; then run the check.",
            Engine is null ? TweakPreset.Safe : Engine.Options.Preset, rowsFirst: true);
        Network = new ModulePageViewModel(this, "Network", "Network", "\uE839",
            "Power saving off on wired adapters: Energy-Efficient Ethernet, Green Ethernet and the vendor's own link power saving, plus Interrupt Moderation on desktops. Each change restarts the adapter once (2-5 seconds offline), no reboot.",
            Engine is null ? TweakPreset.Safe : Engine.Options.Preset);
        // One page, three groups: startup tasks, services and scheduled tasks are the same user
        // concern - things that run on their own - and three top-level tabs made the rail longer
        // without making anything easier to find. Rows keep their own module ("Boot tasks",
        // "Services", "Tasks") so the undo script, the journal and every tweak id are untouched.
        Background = new BackgroundPageViewModel(this, Engine is null ? TweakPreset.Safe : Engine.Options.Preset);
        Recommendations = new RecommendationsPageViewModel(this);
        Safety = new SafetyPageViewModel(this);
        // Temporarily on this version: Gpu tab is omitted by default and only inserted (after Network) if an AMD GPU is detected.
        Pages = new ObservableCollection<PageViewModel> { Home, Interrupts, Power, Network, Background, Recommendations, Safety };
        _selected = Home;
        RestartCommand = new RelayCommand(() =>
        {
            if (Ui.Confirm("Restart now", "Restart Windows now? Save your work first.")) Ui.Restart();
        });
        OpenSupportCommand = new RelayCommand(() => Ui.Open("https://github.com/sponsors/Kareem-Shabaka"));
        OpenPatreonCommand = new RelayCommand(() => Ui.Open("https://patreon.com/StutterGuard"));
        OpenGitHubCommand = new RelayCommand(() => Ui.Open("https://github.com/Kareem-Shabaka/stutter-guard"));
    }

    public IUiHost Ui { get; }
    public TweakEngine? Engine { get; private set; }

    public HomePageViewModel Home { get; }
    public ModulePageViewModel Power { get; }
    public ModulePageViewModel Interrupts { get; }
    public ModulePageViewModel Network { get; }
    public ModulePageViewModel Gpu { get; }
    public BackgroundPageViewModel Background { get; }
    public RecommendationsPageViewModel Recommendations { get; }

    /// <summary>The last interrupt check, kept across page rebuilds.</summary>
    public CheckResult? LastCheck { get; set; }
    public SafetyPageViewModel Safety { get; }
    public ObservableCollection<PageViewModel> Pages { get; }

    public RelayCommand RestartCommand { get; }
    public RelayCommand OpenSupportCommand { get; }
    public RelayCommand OpenPatreonCommand { get; }
    public RelayCommand OpenGitHubCommand { get; }

    public bool RestorePointDone { get; set; }

    public PageViewModel? SelectedPage
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            // The tier control lives in the shell now, so it has to follow the tab that owns the
            // tier: one control, and the tab it edits is the one on screen.
            OnPropertyChanged(nameof(TierEditor));
            OnPropertyChanged(nameof(HasTierEditor));
            if (value is not null) _ = value.RefreshAsync();
        }
    }

    /// <summary>
    /// The selected page when it owns a cost tier, for the single tier control in the shell.
    /// Null on Home, Recommendations and Safety: those pages have nothing to tier, and the bar
    /// hides rather than showing a control that would do nothing.
    /// </summary>
    public ModulePageViewModel? TierEditor => SelectedPage as ModulePageViewModel;

    public bool HasTierEditor => SelectedPage is ModulePageViewModel;

    public bool Loading
    {
        get => _loading;
        private set => Set(ref _loading, value);
    }

    public string LoadingText
    {
        get => _loadingText;
        private set => Set(ref _loadingText, value);
    }

    /// <summary>Applied tweaks whose live state was undone behind the app's back (a driver update).</summary>
    public int DriftedCount
    {
        get => _driftedCount;
        private set
        {
            if (Set(ref _driftedCount, value)) OnPropertyChanged(nameof(HasDrift));
        }
    }

    public bool HasDrift => _driftedCount > 0;

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public bool RestartNeeded
    {
        get => _restartNeeded;
        set => Set(ref _restartNeeded, value);
    }

    public bool GlobalBusy
    {
        get => _globalBusy;
        private set => Set(ref _globalBusy, value);
    }

    public string Version => BuildInfo.Version + ", built " + BuildTime;

    /// <summary>When this .exe was published: makes an old copy obvious.</summary>
    public static string BuildTime
    {
        get
        {
            try { return Environment.ProcessPath is { } p ? File.GetLastWriteTime(p).ToString("yyyy-MM-dd HH:mm") : "?"; }
            catch { return "?"; }
        }
    }

    public void SetGlobalBusy(bool busy) => GlobalBusy = busy;

    /// <summary>A restart is warranted for a reason a row status can't express (a failed adapter restart).</summary>
    public void ForceRestartNeeded() { _restartForced = true; RestartNeeded = true; }

    /// <summary>The Home page scanned for drift: keep the status line and the Safety count in step.</summary>
    public void OnDriftScanned(int driftedCount)
    {
        DriftedCount = driftedCount;
        if (driftedCount > 0) StatusText = $"{driftedCount} tweak(s) drifted \u2014 see Home";
    }

    /// <summary>Exactly which applied tweaks were reset, for a caller that wants to list them.</summary>
    public IReadOnlyList<ITweak> DriftedTweaks => Engine?.DriftedTweaks() ?? (IReadOnlyList<ITweak>)Array.Empty<ITweak>();

    /// <summary>
    /// Async wrapper around <see cref="TweakEngine.HealDrifted"/>: does the work off the UI thread,
    /// flags a restart when a re-applied tweak needs one, and refreshes every page afterwards.
    /// </summary>
    public async Task<IReadOnlyList<TweakResult>> HealDriftedAsync(IProgress<string>? progress = null)
    {
        if (Engine is not { } engine) return Array.Empty<TweakResult>();
        var results = await Task.Run(() => engine.HealDrifted(progress));
        if (results.Any(r => r.Ok)) DriftWatcher.Remember(engine);
        if (results.Any(r => r.Ok && r.Tweak.Info.NeedsReboot)) ForceRestartNeeded();
        // The follow-up a heal runs (an adapter restart) can fail while the registry write succeeded.
        // That leaves the change on disk and not in effect, which is what the restart banner is for.
        if (engine.LastFinishErrors.Count > 0) ForceRestartNeeded();
        await RefreshAllAsync();
        return results;
    }
    public async Task InitializeAsync()
    {
        Loading = true;
        LoadingText = "Scanning this PC...";
        try
        {
            var (profile, journal) = await Task.Run(() =>
            {
                var p = Detector.Detect(s => Ui.Post(() => LoadingText = s));
                return (p, Journal.OpenDefault());
            });
            Engine = new TweakEngine(profile, journal);
            Home.Load(profile);
            ReloadPages();
            Loading = false;
            await RefreshAllAsync();
        }
        catch (Exception ex)
        {
            LoadingText = "The scan failed: " + ex.Message;
            Log.Error("Scan failed: " + ex);
        }
    }

    /// <summary>Rebuild every module page from the engine's catalog (after options change).</summary>
    /// <param name="carryTicks">False when the tweak preset changed: rows must re-decide rather than keep old ticks.</param>
    public void ReloadPages(bool carryTicks = true)
    {
        var e = Engine;
        if (e is null) return;
        Home.LoadBench();
        Power.OptionsPanel = new PowerOptionsViewModel(this, e.Options, e.Profile);
        Interrupts.OptionsPanel = new InterruptOptionsViewModel(this, e);
        Network.OptionsPanel = new NetworkSummaryViewModel(e.Profile);
        Power.Load(e, carryTicks);
        Interrupts.Load(e, carryTicks);
        Network.Load(e, carryTicks);
        Background.Load(e, carryTicks);
        Recommendations.Load(e);

        // Temporarily on this version: only show the GPU tab if an AMD GPU is detected (until NVIDIA tweaks land)
        bool hasAmdGpu = e.Profile.Gpus.Any(g => g.Vendor == GpuVendor.Amd);
        if (hasAmdGpu)
        {
            if (!Pages.Contains(Gpu))
            {
                int netIdx = Pages.IndexOf(Network);
                if (netIdx >= 0) Pages.Insert(netIdx + 1, Gpu);
                else Pages.Add(Gpu);
            }
            Gpu.OptionsPanel = new GpuSummaryViewModel(e.Profile);
            Gpu.Load(e, carryTicks);
        }
        else
        {
            if (Pages.Contains(Gpu))
            {
                if (_selected == Gpu) SelectedPage = Home;
                Pages.Remove(Gpu);
            }
        }
        if (Power.OptionsPanel is PowerOptionsViewModel pov)
        {
            var target = new Core.Tweaks.PowerPlanTarget(e.Journal, () => e.Options);
            pov.PlanDescription = "Target plan: " + target.Describe();
        }
        OnPropertyChanged(nameof(Pages));
        _ = RefreshAllAsync();
    }

    public async Task RefreshAllAsync()
    {
        foreach (var p in Pages.OfType<ModulePageViewModel>()) await p.RefreshAsync();
        await Safety.RefreshAsync();
    }

    /// <summary>Called by the 5-second timer: refresh only the visible page, never overlapping.</summary>
    public async Task RefreshVisibleAsync()
    {
        if (Engine is null || GlobalBusy) return;
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            if (SelectedPage is not null) await SelectedPage.RefreshAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    public void OnRowsUpdated()
    {
        var modules = Pages.OfType<ModulePageViewModel>().ToList();
        // The per-page preview is what makes a preset pick visible: it says what Apply selected would do.
        foreach (var page in modules) page.RecomputeSelectionSummary();
        var rows = modules.SelectMany(p => p.Rows).ToList();
        Home.UpdateCounts(rows);
        int applied = rows.Count(r => r.Status == TweakStatus.Applied);
        int pending = rows.Count(r => r.Status == TweakStatus.PendingReboot);
        int drifted = rows.Count(r => r.Status == TweakStatus.Drifted);
        // Half derived, half sticky. Reverting the last pending row clears the derived half. The
        // forced half outlives the rows on purpose: a follow-up that failed after its registry write
        // left a change on disk and not in effect, and only the reboot the banner asks for clears
        // that - a refresh must not be able to make the prompt go quiet while the change is pending.
        RestartNeeded = pending > 0 || _restartForced;
        DriftedCount = drifted;
        StatusText = $"{applied} applied \u00B7 {pending} pending restart \u00B7 {drifted} drifted";
    }

    /// <summary>A restore point before the first apply of each session.</summary>
    public async Task<bool> EnsureRestorePointAsync()
    {
        if (RestorePointDone) return true;
        SetGlobalBusy(true);
        Safety.Message = "Creating a restore point before the first change...";
        var point = await Task.Run(() => RestorePoint.Create("Stutter Guard", Safety.TurnOnProtection, Engine?.Journal));
        bool ok = point.Ok;
        string msg = point.Message;
        if (point.TurnedProtectionOn) Safety.Message = "System Protection was off; it was turned on and recorded so Revert everything can put it back.";
        SetGlobalBusy(false);
        if (ok)
        {
            RestorePointDone = true;
            Safety.Message = "Restore point created.";
            return true;
        }
        bool go = Ui.Confirm("No restore point",
            "Windows couldn't create a restore point:\n\n" + msg +
            "\n\nThe app still keeps its own backups and journal for every change. Continue without a restore point?");
        if (go) RestorePointDone = true;
        return go;
    }
}
