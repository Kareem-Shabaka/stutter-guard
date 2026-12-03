using System.Globalization;
using DpcTweaker.Core.Detection;
using DpcTweaker.Core.Infra;
using DpcTweaker.Core.Model;
using DpcTweaker.Core.Native;

namespace DpcTweaker.Core.Tweaks;

public sealed record PowerSettingDef(
    string Key,
    string Title,
    Guid Sub,
    Guid Setting,
    Func<AppOptions, uint> Target,
    Func<uint, string> Format,
    string What,
    string Why,
    string Cost,
    Evidence Evidence,
    TweakCost CostClass,
    bool InFull,
    bool InDevicesOnly,
    bool DesktopOnly = false,
    /// <summary>
    /// Only exists on a CPU that reports a PPM efficiency class above 0 (an Intel hybrid part). Windows
    /// keeps a separate copy of a class-scoped processor setting per class, so the class-0 row cannot
    /// reach the E-cores this app deliberately sends network and audio interrupts to.
    /// </summary>
    bool ClassOne = false,
    /// <summary>
    /// A vendor overlay setting: built only when this machine's target (or active) plan actually carries
    /// the GUID. On anything but an AMD machine with the chipset driver installed it never does.
    /// </summary>
    bool AmdOverlay = false);

/// <summary>The power settings of the desktop's tuned Ultimate plan (all verified by tweak-audit.ps1 on SHABAKA-B4).</summary>
public static class PowerSettings
{
    public static readonly Guid Proc = new("54533251-82be-4824-96c1-47b60b740d00");
    public static readonly Guid Usb = new("2a737441-1930-4402-8d77-b2bebba308a3");
    public static readonly Guid Disk = new("0012ee47-9041-4b5d-9b77-535fba8b1442");
    public static readonly Guid Pcie = new("501a4d13-42af-4429-9fd1-a8218c268e20");
    public static readonly Guid Display = new("7516b95f-f776-4464-8c53-06167f40cc99");
    public static readonly Guid Wireless = new("19cbb8fa-5279-450e-9fac-8a3d5fedd0c1");
    public static readonly Guid IoCoalescing = new("2e601130-5351-4d9d-8e04-252966bad054");
    public static readonly Guid Steering = new("48672f38-7a9a-4bb2-8bf8-3d85be19de4e");

    /// <summary>CPMINCORES: minimum unparked cores, PPM class 0. The same GUID the parking row writes.</summary>
    public static readonly Guid CoreParkingAc = new("0cc5b647-c1df-4637-891a-dec35c318583");

    /// <summary>CPMINCORES1: the class-1 copy, which is the E-core class on an Intel hybrid part.</summary>
    public static readonly Guid CoreParkingAcClass1 = new("0cc5b647-c1df-4637-891a-dec35c318584");

    private static string Num(uint v) => v.ToString(CultureInfo.InvariantCulture);
    private static string Pct(uint v) => v + "%";
    private static string Ms(uint v) => v + " ms";
    private static string Never(uint v) => v == 0 ? "Never" : TimeSpan.FromSeconds(v).ToString() ;
    private static Func<uint, string> Names(params string[] names) => v => v < names.Length ? names[v] : Num(v);
    /// <summary>
    /// True only when this run also pins every core unparked, which is what makes a 5-second check
    /// interval safe. The interval governs the core-parking algorithm as well as the P-state algorithm,
    /// so on a plan that leaves parking active it would postpone a parking decision by up to 5 seconds.
    /// Balanced is the path that deliberately leaves parking alone, so there the interval stays stock.
    /// </summary>
    public static bool ParkingHeldOff(AppOptions o) =>
        o.PlanTarget != PlanTargetKind.Balanced && o.PowerProfile == PowerProfileKind.Full;

    public static readonly PowerSettingDef[] All =
    {
        new("usb.selective-suspend", "USB selective suspend", Usb, new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226"),
            _ => 0, Names("Disabled", "Enabled"),
            "Stops Windows suspending idle USB ports.",
            "No wake-up hitch on mouse, keyboard, audio or Bluetooth.", "A little idle power.", Evidence.Documented, TweakCost.Small, true, true),
        new("usb.link-power", "USB 3 link power management", Usb, new("d4e98f31-5ffe-4ce1-be31-1b38b384c009"),
            _ => 0, Names("Off", "Minimum power savings", "Moderate power savings", "Maximum power savings"),
            "Keeps USB 3 links out of their U1/U2 sleep states.",
            "No link wake delay on USB 3 devices.", "A little idle power.", Evidence.Documented, TweakCost.Small, true, true),
        new("cpu.epp", "Energy performance preference (EPP)", Proc, new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"),
            _ => 0, Pct,
            "Tells the CPU's own boost logic to favour performance over saving power.",
            "Fastest clock response to bursts of work.", "More power at light load.", Evidence.Documented, TweakCost.Small, true, false),
        new("cpu.epp-latency", "Latency-sensitivity hint EPP", Proc, new("4b70f900-cdd9-4e66-aa26-ae8417f98173"),
            _ => 0, Pct,
            "The EPP Windows uses while it thinks something latency-sensitive is running.",
            "Insurance: moot with EPP at 0.", "None beyond EPP 0.", Evidence.Documented, TweakCost.Free, true, false),
        new("cpu.min-state", "Minimum processor state", Proc, new("893dee8e-2bef-41e0-89c6-b55d0929964c"),
            _ => 100, Pct,
            "Sets a clock floor.",
            "No ramp-up delay between bursts.", "More idle power and heat.", Evidence.Documented, TweakCost.Small, true, false),
        new("cpu.max-state", "Maximum processor state", Proc, new("bc5038f7-23e0-4960-96da-33abaf5935ec"),
            _ => 100, Pct,
            "Lets the CPU use its full speed.",
            "Already 100% on stock plans; checked.", "None.", Evidence.Documented, TweakCost.Free, true, false),
        new("cpu.throttle", "Allow throttle states", Proc, new("3b04d4fd-1cc7-4f23-ab1c-d1337819c4bb"),
            _ => 0, Names("Off", "On", "Automatic"),
            "Turns off clock throttling states.",
            "Probably a no-op on Ryzen; zero risk.", "None.", Evidence.Documented, TweakCost.Free, true, false),
        new("cpu.idle-disable", "Idle disable", Proc, new("5d76a2ca-e8c0-402f-a133-2158492d58ad"),
            o => o.CState == CStateMode.Off ? 1u : 0u, Names("Idle allowed", "Idle disabled"),
            "Whether cores may idle at all. Only the Off C-state mode disables idle.",
            "Light mode keeps idle on and caps it at C1 instead.", "Off mode: cores never rest, much hotter.", Evidence.Measured, TweakCost.Free, true, false),
        new("cpu.idle-max", "Processor idle state maximum", Proc, new("9943e905-9a30-4ec1-9b99-44dd3b76f7a2"),
            o => o.CState == CStateMode.Deep ? 0u : 1u, v => v == 0 ? "0 (no cap)" : "C" + v,
            "Light C-states: cores may only enter C1, never deep sleep (CC6).",
            "Waking a core from deep sleep costs time on every interrupt. On the desktop: Core C6 0%, C1 about 94%.",
            "About 20 W more at idle on the desktop (50 W vs 30 W package).", Evidence.Measured, TweakCost.Small, true, false),
        new("cpu.idle-promote", "Idle promote threshold", Proc, new("7b224883-b3cc-4d79-819f-8374152cbe7c"),
            o => o.CState == CStateMode.Deep ? 60u : 100u, Pct,
            "How busy a core must be before Windows lets it go to a deeper idle state.",
            "100 = never promotes past the shallowest state.", "Part of the C1 cap.", Evidence.Measured, TweakCost.Small, true, false),
        new("cpu.idle-demote", "Idle demote threshold", Proc, new("4b92d758-5a24-4851-a470-815d78aee119"),
            o => o.CState == CStateMode.Deep ? 40u : 100u, Pct,
            "When Windows moves a core back to a shallower idle state.",
            "100 = always demotes back to the shallowest.", "Part of the C1 cap.", Evidence.Measured, TweakCost.Small, true, false),
        new("cpu.core-parking", "Core parking: minimum unparked cores", Proc, new("0cc5b647-c1df-4637-891a-dec35c318583"),
            _ => 100, Pct,
            "Keeps every core unparked.",
            "A parked core has to be woken before it can take its first interrupt, and the project's cold-wake probe is what measures that wake; that is the basis for this setting, not a claim that parking costs anything while cores are busy. It also commits you to the manual-affinity architecture: Windows can no longer move a game between cores, so something else has to (Process Lasso, or the Interrupts screen).",
            "More idle power. On an AMD dual-CCD or Intel hybrid CPU, Windows, the V-Cache driver and Thread Director can no longer move a game onto the right cores; that becomes your job.", Evidence.Documented, TweakCost.Small, true, false),
        new("cpu.boost", "Processor performance boost mode", Proc, new("be337238-0d82-4146-a960-4f3749d470c7"),
            _ => 2, Names("Disabled", "Enabled", "Aggressive", "Efficient enabled", "Efficient aggressive", "Aggressive at guaranteed", "Efficient aggressive at guaranteed"),
            "How eagerly the CPU boosts.",
            "Already Aggressive on stock Ultimate; checked.", "None.", Evidence.Documented, TweakCost.Free, true, false),
        new("cpu.check-interval", "Processor performance time check interval", Proc, new("4d2b0152-7d5c-498b-88e2-34345392a2c5"),
            o => ParkingHeldOff(o) ? 5000u : 15u, Ms,
            "How often Windows' power manager re-evaluates CPU performance (stock 15 ms).",
            "Fewer power-manager DPCs (PpmCheck ran 37-90 us each in the desktop's traces). The long interval is only safe because this same plan pins every core unparked: the interval governs the parking decision too, so with parking left active it would defer that decision by up to five seconds. On the Balanced path the target stays at the stock 15 ms for exactly that reason.",
            "None measured.", Evidence.Measured, TweakCost.Small, true, false),
        // ---- efficiency class 1: the E-core class on an Intel hybrid part ----
        // Four of the class-scoped processor settings have a class-1 twin with its own GUID. Emitting
        // them only when the CPU reports a class above 0 keeps a Ryzen screen exactly as it was: on a
        // 9950X3D every logical processor reports class 0, so none of these rows exist there.
        new("cpu.core-parking-class1", "Core parking: minimum unparked cores (efficiency class 1)", Proc, new("0cc5b647-c1df-4637-891a-dec35c318584"),
            _ => 100, Pct,
            "The class-1 copy of the core-parking row: keeps every core of PPM class 1 unparked.",
            "A parked core has to be woken before it can take its first interrupt. The class-0 row cannot keep an E-core awake, and on an Intel hybrid CPU class 1 is the E-core class - the class this app deliberately moves NIC and audio interrupts onto. Documented behaviour of the class-scoped processor settings; not separately A/B measured on this project.",
            "More idle power, as with the class-0 row.", Evidence.Documented, TweakCost.Small, true, false, ClassOne: true),
        new("cpu.min-state-class1", "Minimum processor state (efficiency class 1)", Proc, new("893dee8e-2bef-41e0-89c6-b55d0929964d"),
            _ => 100, Pct,
            "Sets a clock floor for PPM class 1, which is the E-core class on an Intel hybrid CPU.",
            "Same reasoning as the class-0 row, applied to the class the devices were moved to: no ramp-up delay on the cores that take their interrupts.", "More idle power and heat.", Evidence.Documented, TweakCost.Small, true, false, ClassOne: true),
        new("cpu.epp-class1", "Energy performance preference (efficiency class 1)", Proc, new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864"),
            _ => 0, Pct,
            "The class-1 copy of EPP.",
            "With the recommended hybrid policy this app puts NIC and audio interrupts on E-cores, so that class needs the performance-first hint too; class 0 alone leaves them asking for power savings. Documented; not separately A/B measured.", "More power at light load.", Evidence.Documented, TweakCost.Small, true, false, ClassOne: true),
        new("cpu.epp-latency-class1", "Latency-sensitivity hint EPP (efficiency class 1)", Proc, new("4b70f900-cdd9-4e66-aa26-ae8417f98174"),
            _ => 0, Pct,
            "The class-1 copy of the latency-sensitivity EPP hint.",
            "Insurance, as with the class-0 row: moot once EPP for that class is 0.", "None beyond EPP 0.", Evidence.Documented, TweakCost.Free, true, false, ClassOne: true),

        // ---- the boost ceiling, and the AMD overlay's slider ----
        new("cpu.boost-policy", "Processor performance boost policy", Proc, new("45bcc044-d885-43e2-8605-ee0ec6e96b59"),
            _ => 100, Pct,
            "PERFBOOSTPOL: the ceiling the boost mode above works inside. 100 means no ceiling.",
            "The companion to boost mode, and the reason the pair is here: stock Balanced sets this ceiling to 60%, so a core can ask for Aggressive boost and still be held to 60% of it. Microsoft documents the policy as the upper bound on boost. Included because the stock plan contradicts the row above, not because a number was reproduced.",
            "More power and heat under sustained boost.", Evidence.Documented, TweakCost.Free, true, false),
        new("cpu.amd-overlay", "AMD power slider: best performance", new("c763b4ec-0e50-4b6b-9bed-2b92a6ee884e"), new("7ec1751b-60ed-4588-afb5-9819d3d77d90"),
            _ => 3, Names("Battery saver", "Better battery", "Better performance", "Best performance"),
            "The slider AMD's chipset overlay adds to the Balanced plan. Windows' power slider and this overlay use the same 0-3 scale, and 3 is the performance end.",
            "A stock Balanced plan leaves this below the performance end, which is a power-saving hint sitting on the same plan the rest of this screen has just stopped using. Documented from the vendor overlay's presence on the plan; not A/B measured here.",
            "Higher idle power, and on a laptop it applies on battery as well when that option is on.", Evidence.Documented, TweakCost.Small, true, false, AmdOverlay: true),

        new("pcie.aspm", "PCI Express link state power management", Pcie, new("ee12f906-d277-404b-b6da-e5fa1a576df5"),
            _ => 0, Names("Off", "Moderate power savings", "Maximum power savings"),
            "Keeps PCIe links out of their sleep states (OS-controlled ASPM).",
            "No link wake delay for the GPU, NVMe and network card.", "A few watts at idle.", Evidence.Documented, TweakCost.Small, true, true),
        new("disk.ahci-link", "AHCI link power management (HIPM/DIPM)", Disk, new("0b2d69d7-a2a1-449c-9680-f91c70521c60"),
            _ => 0, Names("Active", "HIPM", "HIPM+DIPM", "DIPM", "Lowest"),
            "Keeps SATA links active.",
            "No link wake delay on SATA drives.", "Tiny.", Evidence.Documented, TweakCost.Small, true, true),
        new("disk.ahci-adaptive", "AHCI link power management (adaptive)", Disk, new("dab60367-53fe-4fbc-825e-521d069d2456"),
            _ => 0, Ms,
            "How long a SATA link idles before it may sleep.",
            "0 = never.", "Tiny.", Evidence.Documented, TweakCost.Free, false, true),
        new("disk.turn-off", "Turn off hard disk after", Disk, new("6738e2c4-e8a5-4a42-b16a-e040e769756e"),
            _ => 0, Never,
            "Never spins down or powers off disks.",
            "No spin-up stalls.", "HDDs keep spinning.", Evidence.Documented, TweakCost.Small, true, true),
        new("disk.nvme-primary", "NVMe primary idle timeout / latency tolerance", Disk, new("fc95af4d-40e7-4b6d-835a-56d131dbc80e"),
            _ => 0, Ms,
            "Stops NVMe drives entering their deeper power states.",
            "No wake latency on the boot and game drives.", "A little idle power.", Evidence.Documented, TweakCost.Small, true, true),
        new("disk.nvme-secondary", "NVMe secondary idle timeout / latency tolerance", Disk, new("dbc9e238-6de9-49e3-92cd-8c2b4946b472"),
            _ => 0, Ms,
            "Same, for the secondary NVMe power-state tolerance.",
            "No wake latency on NVMe drives.", "A little idle power.", Evidence.Documented, TweakCost.Small, true, true),
        new("wifi.power", "Wireless adapter power saving", Wireless, new("12bbebe6-58d6-4636-95bb-3217ef867c1a"),
            _ => 0, Names("Maximum performance", "Low power saving", "Medium power saving", "Maximum power saving"),
            "Keeps the Wi-Fi radio at full performance.",
            "No power-save latency on Wi-Fi (Ethernet is still better).", "Wi-Fi uses more power.", Evidence.Documented, TweakCost.Small, true, true),
        new("io.coalescing", "IO coalescing", IoCoalescing, new("c36f0eb4-2988-4a70-8eee-0884fc2c2433"),
            _ => 0, Num,
            "Stops Windows batching IO completions to save power.",
            "Already 0 on stock Ultimate; checked.", "None.", Evidence.Documented, TweakCost.Free, true, false),
        new("cpu.interrupt-steering", "Interrupt steering mode", Steering, new("2bfc24f9-5ea2-4801-8213-3dbae01aa39d"),
            _ => 0, v => v == 0 ? "Default" : "Mode " + v,
            "Puts interrupt steering back to Default.",
            "The Legion's vendor plans had it on \"Processor 1\": every steerable interrupt landed on CPU 1 (about 4,240 DPCs/s there).",
            "None.", Evidence.Measured, TweakCost.Free, true, true),
        new("display.off", "Turn off display after", Display, new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e"),
            _ => 0, Never,
            "Never turns the screen off on this plan.",
            "A screen waking from sleep is a heavy GPU driver event; matches the desktop.", "Screen stays on.", Evidence.Documented, TweakCost.Small, true, false, DesktopOnly: true),
        new("display.dim", "Dim display after", Display, new("17aaa29b-8b43-4b94-aafe-35f64daaf1ee"),
            _ => 0, Never,
            "Never dims the screen on this plan.",
            "Matches the desktop.", "Screen stays bright.", Evidence.Documented, TweakCost.Small, true, false, DesktopOnly: true),
    };
}

/// <summary>Works out which plan the power tweaks write to, and creates the tuned plan on first apply.</summary>
public sealed class PowerPlanTarget
{
    public const string TunedPlanName = "Stutter Guard - Ultimate";
    private const string StateKey = "plan.tuned";

    private readonly Journal _journal;
    private readonly Func<AppOptions> _options;
    private readonly WindowsInfo _windows;

    public PowerPlanTarget(Journal journal, Func<AppOptions> options, WindowsInfo windows)
    {
        _journal = journal;
        _options = options;
        _windows = windows;
    }

    public PlanTargetKind Kind => _options().PlanTarget;
    private string PlanName => _windows.SupportsUltimatePlan ? TunedPlanName : "Stutter Guard - Performance";

    internal static Guid? SelectTemplate(WindowsInfo windows, IReadOnlyCollection<Guid> schemes) =>
        windows.SupportsUltimatePlan ? PowerApi.UltimateTemplate
        : schemes.Contains(PowerApi.HighPerformance) ? PowerApi.HighPerformance
        : schemes.Contains(PowerApi.Balanced) ? PowerApi.Balanced : null;

    public Guid? Template() => Kind != PlanTargetKind.TunedUltimate ? null
        : SelectTemplate(_windows, _windows.SupportsUltimatePlan ? Array.Empty<Guid>() : PowerApi.EnumerateSchemes());

    public Guid? Resolve()
    {
        switch (Kind)
        {
            case PlanTargetKind.Balanced:
                return PowerApi.Exists(PowerApi.Balanced) ? PowerApi.Balanced : null;
            case PlanTargetKind.CurrentActive:
                return PowerApi.GetActive();
            default:
                if (Guid.TryParse(_journal.GetState(StateKey), out var known) && PowerApi.Exists(known)) return known;
                if (!_windows.SupportsUltimatePlan) return null;
                foreach (var g in PowerApi.EnumerateSchemes())
                {
                    string name = PowerApi.GetName(g);
                    if (name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase) || name == TunedPlanName || name == "DPC Latency Tweaker - Ultimate") return g;
                }
                return null;
        }
    }

    public string Describe()
    {
        var g = Resolve();
        if (g is null)
            return Template() is { } source ? PlanName + " (copy of " + PowerApi.GetName(source) + " on first apply)" : "(not found)";
        return PowerApi.GetName(g.Value) + " {" + g + "}";
    }

    /// <param name="tweakId">
    /// The tweak that owns the plan's lifetime. It must be a real, revertible tweak id: the old
    /// "power.plan" pseudo-id belonged to no ITweak, so its plan-created entry could never be
    /// reverted and kept turning up in undo-all.ps1 forever.
    /// </param>
    public Guid Ensure(TweakContext ctx, string tweakId)
    {
        var existing = Resolve();
        if (existing is not null) return existing.Value;
        var source = Template() ?? throw new InvalidOperationException("No compatible power plan or template was found.");
        var g = PowerApi.Duplicate(source);
        try { ctx.Journal.RecordOriginal(tweakId, "plan-created", g.ToString(), false, null, null); }
        catch { PowerApi.Delete(g); throw; }
        try { PowerApi.SetName(g, PlanName); } catch (Exception ex) { Log.Warn("Rename failed: " + ex.Message); }
        _journal.SetState(StateKey, g.ToString());
        _journal.Save();
        Log.Info("Created power plan " + g + " (owned by " + tweakId + ")");
        return g;
    }
}

public sealed class PowerSettingTweak : TweakBase
{
    private readonly PowerSettingDef _def;
    private readonly PowerPlanTarget _target;
    private readonly Func<AppOptions> _options;

    public PowerSettingTweak(TweakInfo info, Journal journal, PowerSettingDef def, PowerPlanTarget target, Func<AppOptions> options)
        : base(info, journal)
    {
        _def = def;
        _target = target;
        _options = options;
    }

    protected override Probe Read()
    {
        var o = _options();
        uint want = _def.Target(o);
        string planned = _def.Format(want) + (o.ApplyOnBattery ? " (plugged in and battery)" : " (plugged in)");
        var plan = _target.Resolve();
        if (plan is null)
        {
            var source = _target.Template();
            if (source is null) return new Probe(false, "(no plan)", planned, "No compatible power plan or template was found.");
            // Ultimate can be a hidden template that Windows only exposes after duplication.
            if (source != PowerApi.UltimateTemplate && !CanRead(source.Value, o.ApplyOnBattery))
                return new Probe(false, "(not on this plan)", planned, "The source plan doesn't expose this setting.");
            return new Probe(false, "(plan not created yet)", planned);
        }

        uint? ac = PowerApi.ReadAc(plan.Value, _def.Sub, _def.Setting);
        if (ac is null) return new Probe(false, "(not on this PC)", planned, "This power setting doesn't exist on this PC.");
        if (!o.ApplyOnBattery) return new Probe(ac == want, _def.Format(ac.Value), planned);

        uint? dc = PowerApi.ReadDc(plan.Value, _def.Sub, _def.Setting);
        if (dc is null) return new Probe(false, _def.Format(ac.Value), planned, "The plan doesn't expose the battery setting.");
        return new Probe(ac == want && dc == want,
            $"{_def.Format(ac.Value)} plugged in, {_def.Format(dc.Value)} on battery", planned);
    }

    private bool CanRead(Guid plan, bool battery) => PowerApi.ReadAc(plan, _def.Sub, _def.Setting) is not null
        && (!battery || PowerApi.ReadDc(plan, _def.Sub, _def.Setting) is not null);

    public override void Apply(TweakContext ctx)
    {
        var o = _options();
        uint want = _def.Target(o);
        if (Read().NotApplicableReason is { } reason) throw new InvalidOperationException(reason);
        Guid plan = _target.Ensure(ctx, PowerModule.PlanActiveId);
        uint? ac = PowerApi.ReadAc(plan, _def.Sub, _def.Setting);
        uint? dc = o.ApplyOnBattery ? PowerApi.ReadDc(plan, _def.Sub, _def.Setting) : null;
        if (ac is null || (o.ApplyOnBattery && dc is null))
            throw new InvalidOperationException("The target plan doesn't expose this setting; no value was written.");
        ctx.Backup.ExportPlanOnce(plan);
        ctx.Journal.RecordOriginal(Info.Id, "power", JournalRestorer.PowerTarget(plan, _def.Sub, _def.Setting, false), true, null, ac.Value.ToString(CultureInfo.InvariantCulture));
        if (dc is not null)
            ctx.Journal.RecordOriginal(Info.Id, "power", JournalRestorer.PowerTarget(plan, _def.Sub, _def.Setting, true), true, null, dc.Value.ToString(CultureInfo.InvariantCulture));
        PowerApi.WriteAc(plan, _def.Sub, _def.Setting, want);
        if (dc is not null) PowerApi.WriteDc(plan, _def.Sub, _def.Setting, want);

        if (PowerApi.GetActive() == plan) PowerApi.SetActive(plan);

        // Read it back. Windows clamps some of these values against what the platform advertises, so a
        // write can succeed and still not be the value that took effect. Saying so is the honest report,
        // and it is the same rule RegistryValueTweak and AffinityTweak already follow - throwing here lets
        // Engine.Apply roll the journal transaction back and show the reason on the row.
        uint? backAc = PowerApi.ReadAc(plan, _def.Sub, _def.Setting);
        if (backAc is null)
            throw new InvalidOperationException($"Wrote {_def.Title}, but it can no longer be read back on the target plan.");
        if (backAc.Value != want)
            throw new InvalidOperationException(
                $"Wrote {_def.Title} = {_def.Format(want)}, but Windows reports {_def.Format(backAc.Value)} " +
                "(the platform clamps this setting to what it supports).");

        if (o.ApplyOnBattery)
        {
            uint? backDc = PowerApi.ReadDc(plan, _def.Sub, _def.Setting);
            if (backDc is null)
                throw new InvalidOperationException($"Wrote {_def.Title} on battery, but it can no longer be read back.");
            if (backDc.Value != want)
                throw new InvalidOperationException(
                    $"Wrote {_def.Title} = {_def.Format(want)} on battery, but Windows reports {_def.Format(backDc.Value)} " +
                    "(the platform clamps this setting to what it supports).");
        }

        Log.Info($"Power {_def.Key} = {want} on {plan} (was {ac}, reads back {backAc})");
    }
}

/// <summary>Makes the target plan the active one.</summary>
public sealed class PlanActiveTweak : TweakBase
{
    private readonly PowerPlanTarget _target;

    public PlanActiveTweak(TweakInfo info, Journal journal, PowerPlanTarget target) : base(info, journal)
    {
        _target = target;
    }

    protected override Probe Read()
    {
        var active = PowerApi.GetActive();
        string current = active is null ? "?" : PowerApi.GetName(active.Value);
        var plan = _target.Resolve();
        if (active is null || (plan is null && _target.Template() is null))
            return new Probe(false, current, "(no plan)", "No compatible power plan or active plan could be read.");
        if (plan is null) return new Probe(false, current, _target.Describe());
        return new Probe(active == plan, current, PowerApi.GetName(plan.Value));
    }

    public override void Apply(TweakContext ctx)
    {
        var active = PowerApi.GetActive() ?? throw new InvalidOperationException("The active power plan could not be read.");
        Guid plan = _target.Ensure(ctx, PowerModule.PlanActiveId);
        ctx.Journal.RecordOriginal(Info.Id, "power-active", "active", true, null, active.ToString());
        PowerApi.SetActive(plan);
        Log.Info("Active power plan -> " + plan);
    }
}

public static class PowerModule
{
    /// <summary>The row that owns the tuning plan's lifetime; created plans are journaled under it.</summary>
    public const string PlanActiveId = "power.active";

    /// <summary>Live read of a CPU power setting that this path no longer applies.</summary>
    private static Probe PowerLeftoverProbe(PowerPlanTarget target, PowerSettingDef? def)
    {
        var plan = target.Resolve();
        if (def is null || plan is null)
            return new Probe(true, "applied earlier", "revert to what it was before the app",
                Note: "This path no longer applies it. Revert restores the recorded value.");
        uint? ac = PowerApi.ReadAc(plan.Value, def.Sub, def.Setting);
        return new Probe(true,
            ac is null ? "(not on this PC)" : def.Format(ac.Value),
            "revert to what it was before the app",
            Note: "Not applied on the Balanced path. Tick it and press Revert selected to put the value back.");
    }
    /// <summary>
    /// True when the plan this path targets carries the setting at all. A vendor overlay is only
    /// present where the vendor's driver put it, so this is answered by reading the GUID rather than
    /// assumed from the CPU name; a plan that does not exist yet falls back to the active one.
    /// </summary>
    private static bool PlanExposes(PowerPlanTarget target, PowerSettingDef d)
    {
        try
        {
            var plan = target.Resolve() ?? PowerApi.GetActive();
            return plan is not null && PowerApi.ReadAc(plan.Value, d.Sub, d.Setting) is not null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Couldn't read {d.Key} on the target plan: {ex.Message}");
            return false;
        }
    }

    public static IEnumerable<ITweak> Build(SystemProfile profile, Journal journal, Func<AppOptions> options)
    {
        var target = new PowerPlanTarget(journal, options, profile.Windows);
        var plannedPower = new HashSet<string>(StringComparer.OrdinalIgnoreCase);


        // power.active starts with "power." and would otherwise be swept up by the leftover loop at the
        // end of this method, which would emit a duplicate row beside the real PlanActiveTweak.
        plannedPower.Add(PlanActiveId);

        yield return new PlanActiveTweak(new TweakInfo
        {
            Id = PlanActiveId,
            Module = "Power",
            Group = "Plan",
            Title = "Use the tuned plan",
            What = profile.Windows.SupportsUltimatePlan
                ? "Makes the chosen plan active. The tuned path uses Ultimate Performance."
                : "Makes the chosen plan active. The tuned path copies High Performance (or Balanced if High Performance is absent).",
            Why = "Every setting below lives in that plan. Which plan is chosen decides how a game gets onto the right cores.",
            Cost = "On the Ultimate path it commits you to the manual-affinity architecture: Windows stops parking cores, so it also stops moving a game between CCDs or between P-cores and E-cores, and placement becomes yours (Process Lasso, or the Interrupts screen). The Balanced path is the other trade: parking stays, so Windows and the vendor driver keep placing the game, but none of the CPU settings below can be applied.",
            Evidence = Evidence.Measured,
            CostClass = TweakCost.Small,
            Risk = Risk.Low,
        }, journal, target);

        var o = options();
        // One question, asked once: does this CPU report any PPM efficiency class above 0? False on
        // every Ryzen (all 32 logical processors are class 0 on the reference 9950X3D), true on an
        // Intel hybrid part, where the recommended device policy moves NIC and audio to the E-cores.
        bool hasEfficiencyClasses = profile.Cpu.Cpus.Any(c => c.EfficiencyClass > 0);
        bool amdVendor = profile.CpuVendor.Contains("AMD", StringComparison.OrdinalIgnoreCase);
        foreach (var d in PowerSettings.All)
        {
            bool inProfile = o.PowerProfile == PowerProfileKind.Full ? d.InFull : d.InDevicesOnly;
            if (!inProfile) continue;

            // The row above tells the user the Balanced path applies none of these CPU settings. Until now
            // that was prose: Balanced + Full wrote them into Windows' shared Balanced plan anyway, which
            // mutates a plan the app does not own and does not intend to tune on that path.
            if (d.Sub == PowerSettings.Proc && o.PlanTarget == PlanTargetKind.Balanced) continue;
            if (d.DesktopOnly && profile.IsLaptop) continue;
            if (profile.Windows.IsLegacy && (d.ClassOne || d.AmdOverlay || d.Key is "cpu.epp" or "cpu.epp-latency" or "cpu.interrupt-steering" or "cpu.check-interval"
                    || d.Key.StartsWith("disk.nvme-", StringComparison.Ordinal))) continue;
            if (!profile.Windows.SupportsUsb3LinkPower && d.Key == "usb.link-power") continue;
            // A class-1 row on a CPU with no class 1 would be a switch the platform has no use for.
            if (d.ClassOne && !hasEfficiencyClasses) continue;
            // The vendor overlay is only offered where the plan really carries it. The vendor test comes
            // first so an Intel machine never reads a GUID that cannot be there.
            if (d.AmdOverlay && !(amdVendor && PlanExposes(target, d))) continue;
            plannedPower.Add("power." + d.Key);

            yield return new PowerSettingTweak(new TweakInfo
            {
                Id = "power." + d.Key,
                Module = "Power",
                Group = d.Sub == PowerSettings.Proc ? "CPU" : "Devices",
                Title = d.Title,
                What = d.What,
                Why = d.Why,
                Cost = d.Cost,
                CanBreak = "Nothing; it's a power-plan value. Revert puts the old value back.",
                Evidence = d.Evidence,
                CostClass = d.CostClass,
                Risk = Risk.Low,
            }, journal, d, target, options);
        }

        yield return new RegistryValueTweak(new TweakInfo
        {
            Id = "power.fast-startup",
            Module = "Power",
            Group = "Windows",
            Title = "Fast Startup off",
            What = "HiberbootEnabled = 0: shutting down really shuts down instead of hibernating the kernel.",
            Why = "With Fast Startup, drivers resume in their old state, and interrupt, MSI and GPU-key changes only take effect after a real restart.",
            Cost = "Cold boots take a few seconds longer.",
            CanBreak = "Nothing known.",
            Evidence = Evidence.Documented,
            CostClass = TweakCost.Free,
            Risk = Risk.Low,
            NeedsReboot = true,
        }, journal, @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled",
            Microsoft.Win32.RegistryValueKind.DWord, 0,
            () => profile.Windows.SupportsFastStartup ? null : "Fast Startup was introduced in Windows 8.");

        plannedPower.Add("power.fast-startup");

        // Anything the app wrote earlier that this run no longer plans, anywhere on the Power screen: a
        // CPU setting on a path that stopped writing it (Balanced), a row that left the profile when Full
        // became DevicesOnly, or a class-scoped setting whose class this CPU no longer reports after a
        // swap. One rule covers all three, and every leftover row is revert-only so nothing is lost.
        foreach (string id in journal.TweakIds().Where(i => i.StartsWith("power.", StringComparison.OrdinalIgnoreCase)))
        {
            if (plannedPower.Contains(id)) continue;
            if (!(journal.IsApplied(id) || journal.OriginalsFor(id).Count > 0)) continue;
            string key = id["power.".Length..];
            var def = PowerSettings.All.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));
            yield return new LeftoverTweak(
                LeftoverTweak.MakeInfo(id, "Power",
                    (def?.Title ?? key) + ": set earlier, not part of this plan now",
                    "The app applied this setting earlier. This run does not plan it - a different power path, " +
                    "a narrower profile, or a CPU that no longer reports this setting. It is still on this PC. " +
                    "Revert puts back the value it had before the app.",
                    // A class-scoped setting orphaned by a CPU swap resolves to no def; its id still says CPU.
                    group: (def is not null ? def.Sub == PowerSettings.Proc : id.StartsWith("power.cpu.", StringComparison.OrdinalIgnoreCase)) ? "CPU" : "Devices"),
                journal, () => PowerLeftoverProbe(target, def));
        }
    }
}
