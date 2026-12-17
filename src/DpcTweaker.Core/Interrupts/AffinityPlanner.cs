using System.Globalization;
using DpcTweaker.Core.Detection;
using DpcTweaker.Core.Native;

namespace DpcTweaker.Core.Interrupts;

/// <summary>Why a device gets a core, in priority order (spec step 4).</summary>
public enum DeviceRole { Gpu, Input, Audio, Network, OtherUsb, Rest }

/// <summary>
/// Where non-game devices go on an Intel hybrid CPU (P-cores and E-cores).
/// <para>
/// The default keeps every spare P-core for the game, which is the strongest isolation but can
/// override the measured core ranking. The other two modes trade isolation for capacity or for
/// trusting the benchmark, and are what an Alder Lake owner reaching for "why is my NIC on an
/// E-core?" actually needs.
/// </para>
/// </summary>
public enum HybridDevicePolicy
{
    /// <summary>Audio, Network and secondary USB go to E-cores so every spare P-core stays free for the game.</summary>
    EcoresForNetAudio,
    /// <summary>Keep a game pool of P-cores, then use any P-cores still spare before spilling onto E-cores.</summary>
    PcoresWhenAvailable,
    /// <summary>Ignore P/E for ranking: order purely by the measured benchmark, E-cores included.</summary>
    BenchmarkDecides,
}

/// <summary>A physical core that may take devices, best first.</summary>
public sealed record RankedCore(int Cpu, int CoreId, int Rank, bool PerformanceCore, string Detail);

/// <summary>
/// The RSS keywords that make NDIS spread receive queues over exactly the cores an adapter is
/// pinned to. *MaxRssProcessors counts <em>logical</em> processors and *RssMaxProcNumber is an
/// inclusive logical-processor number, so on an SMT CPU both must be scaled by the core's thread
/// count: "2 processors starting at 20" covers LPs 20 and 21, which are the two threads of ONE
/// core, not two cores.
/// </summary>
public sealed record RssPlan(int BaseProcNumber, int MaxProcNumber, int NumProcessors, int ThreadsPerCore)
{
    public string Describe() =>
        $"{NumProcessors} logical processor(s), LPs {BaseProcNumber}-{MaxProcNumber} ({ThreadsPerCore} thread(s) per core)";
}

public sealed class Assignment
{
    public required PciDevice Device { get; init; }
    public required DeviceRole Role { get; init; }
    public required int[] Cpus { get; init; }
    public bool Shared { get; init; }
    /// <summary>Already pinned here before, in line with the rules, so the plan keeps it.</summary>
    public bool Kept { get; init; }
    /// <summary>For a network adapter: the RSS keywords that cover these cores exactly.</summary>
    public RssPlan? Rss { get; init; }
    public required string Reason { get; init; }

    /// <summary>
    /// The logical processors this device's interrupts are allowed on.
    /// <para>
    /// Usually the pinned CPUs. For a network adapter with an RSS plan it is the whole
    /// BaseProcNumber..MaxRssProcNumber span, because that is what the RSS keywords it is about to
    /// write actually cover: RSS assigns queues by logical processor, so a queue on a sibling the
    /// mask excluded gets its DPC on a different CPU from its own ISR. Two cores means four LPs,
    /// and no core is added by saying so - the extra LPs are siblings of cores already chosen,
    /// which is the case the measurements found non-harmful.
    /// </para>
    /// </summary>
    public int[] MaskCpus => Rss is { } r && !Kept
        ? Enumerable.Range(r.BaseProcNumber, Math.Max(1, r.MaxProcNumber - r.BaseProcNumber + 1)).ToArray()
        : Cpus;

    public ulong Mask => MaskCpus.Aggregate(0UL, (m, c) => m | (1UL << c));
    public string CpuText => (MaskCpus.Length == 1 ? "CPU " : "CPUs ") + string.Join(", ", MaskCpus);
}

public sealed class AffinityPlan
{
    public bool Applicable { get; internal set; } = true;
    public string? NotApplicableReason { get; internal set; }

    /// <summary>
    /// Turns placement off for a path that cannot support it, with the reason shown in place of the plan.
    /// <para>
    /// Used by the Balanced path, and by any path that leaves core parking active on a CPU whose game
    /// cores depend on it: pinning a device to a core Windows may park means every interrupt pays a
    /// wake-up first, which is worse than not pinning at all.
    /// </para>
    /// </summary>
    internal void Suppress(string reason)
    {
        Applicable = false;
        NotApplicableReason = reason;
    }
    public List<int> ReservedCpus { get; init; } = new();
    public string ReservedReason { get; init; } = "";
    /// <summary>
    /// The logical processors devices are pinned to: the union of each assignment's
    /// <see cref="Assignment.MaskCpus"/>.
    /// <para>
    /// Not expanded to every SMT sibling of every device. The background mask validated on the
    /// reference 9950X3D keeps each pinned LP's sibling free, and sibling contention measured as
    /// non-harmful for wake latency there: a pegged sibling lowered p99 from 465 to 19 us because it
    /// holds the core out of its sleep states. Expanding every core would exclude twice as many
    /// logical processors for no measured benefit.
    /// </para>
    /// <para>
    /// One exception, and it is not a preference: a network adapter with an RSS plan covers a
    /// contiguous logical-processor range, so its siblings are included. Leaving them out would let
    /// background work sit on an LP the adapter's receive queues are assigned to while its
    /// interrupts were confined elsewhere - the disagreement this property exists to avoid.
    /// </para>
    /// </summary>
    public List<int> DeviceCpus { get; init; } = new();
    public List<RankedCore> Candidates { get; init; } = new();
    public List<Assignment> Assignments { get; init; } = new();
    public List<string> Notes { get; init; } = new();
    public string RankingSource { get; init; } = "";

    public Assignment? For(PciDevice d) =>
        Assignments.FirstOrDefault(a => string.Equals(a.Device.InstanceId, d.InstanceId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Game-core-aware interrupt placement. Pure logic on detected data, so it is tested
/// without hardware: reserve the cores games need, rank the rest (benchmark when there
/// is one, Windows' preferred-core ranking otherwise), then hand out cores best-first in
/// order of how latency-critical each device is.
/// </summary>
public static class AffinityPlanner
{
    internal sealed class PhysCore   // internal only so the self-tests can exercise RssFor
    {
        public int Id;
        public int First;
        public List<int> Threads = new();
        public int Eff;
        public int L3;
        public int Sched;
    }

    /// <param name="keepValidPins">Keep a device on the core it's already pinned to when that core is allowed
    /// (not kept free, a first thread, not taken by a more important device).</param>
    /// <summary>P-cores kept for the game in <see cref="HybridDevicePolicy.PcoresWhenAvailable"/>, on top of CPU 0/1.</summary>
    public const int HybridGamePoolPcores = 4;

    public static AffinityPlan Plan(CpuTopology topo, IReadOnlyList<CpuSetEntry> sets, BenchResult? bench,
        IReadOnlyList<PciDevice> devices, bool keepValidPins = false,
        HybridDevicePolicy hybridPolicy = HybridDevicePolicy.EcoresForNetAudio)
    {
        if (topo.MultipleProcessorGroups || topo.LogicalCount > 64)
            return new AffinityPlan { Applicable = false, NotApplicableReason = "More than 64 logical CPUs (several processor groups): interrupt placement stays read-only in this version." };

        // Physical cores, group 0.
        var cores = topo.Cpus.GroupBy(c => c.CoreId).Select(g => new PhysCore
        {
            Id = g.Key,
            First = g.Min(c => c.Index),
            Threads = g.Select(c => c.Index).OrderBy(x => x).ToList(),
            Eff = g.First().EfficiencyClass,
            L3 = g.First().L3Id,
            Sched = g.Max(c => sets.FirstOrDefault(s => s.Group == 0 && s.LogicalIndex == c.Index)?.SchedulingClass ?? 0),
        }).OrderBy(c => c.First).ToList();

        if (cores.Count < 2)
            return new AffinityPlan { Applicable = false, NotApplicableReason = "Single-core CPU: there is no other core to move interrupts to." };

        bool schedVaries = cores.Select(c => c.Sched).Distinct().Count() > 1;
        int maxEff = cores.Max(c => c.Eff);
        bool hybrid = topo.IsHybrid;

        var core0 = cores.First(c => c.Threads.Contains(0));

        // "Top" for reservations: Windows' preferred-core ranking, then the benchmark's speed (only when
        // speed differences exceed the 5% measurement noise floor across non-0 cores), then the lowest CPU number.
        double SpeedOf(PhysCore c)
        {
            if (bench?.For(c.First) is not { } b || b.SpeedMs <= 0) return double.MaxValue;
            return CoreBenchmark.AdjustSpeedMs(b.SpeedMs, b.EtwStolenSpeedUs, b.IsrPercent, b.DpcPercent);
        }
        bool speedVaries = false;
        if (bench is not null)
        {
            var speeds = cores.Where(c => c.Id != core0.Id).Select(SpeedOf).Where(s => s < double.MaxValue).ToList();
            if (speeds.Count >= 2) speedVaries = speeds.Max() - speeds.Min() > speeds.Average() * 0.05;
        }
        var byTop = cores.OrderByDescending(c => c.Sched)
            .ThenBy(c => speedVaries ? SpeedOf(c) : 0)
            .ThenBy(c => c.First).ToList();
        bool haveTopInfo = schedVaries || speedVaries;

        var reserved = new HashSet<int> { core0.Id };
        string reason;

        if (topo.IsMultiCcd && !hybrid)
        {
            int gameL3;
            if (topo.IsDualCcdX3D)
            {
                gameL3 = topo.VCacheGroup!.Id;
                reason = $"CPU 0/1 and the V-Cache CCD (CPUs {topo.VCacheGroup.CpuRange()}): that's where games run on an X3D.";
            }
            else
            {
                gameL3 = haveTopInfo ? byTop[0].L3 : core0.L3;
                var g = topo.L3Groups.FirstOrDefault(x => x.Id == gameL3);
                reason = haveTopInfo
                    ? $"CPU 0/1 and the CCD with the top-ranked cores (CPUs {g?.CpuRange()}): games run there."
                    : $"CPU 0/1 and the first CCD (CPUs {g?.CpuRange()}): no core ranking from Windows, so the CCD games usually land on.";
            }
            foreach (var c in cores.Where(c => c.L3 == gameL3)) reserved.Add(c.Id);
        }
        else
        {
            var pool = cores.Where(c => c.Id != core0.Id && (!hybrid || c.Eff == maxEff)).ToList();
            var top = (haveTopInfo
                    ? pool.OrderByDescending(c => c.Sched).ThenBy(c => speedVaries ? SpeedOf(c) : 0).ThenBy(c => c.First)
                    : pool.OrderBy(c => c.First))
                .Take(2).ToList();
            foreach (var c in top) reserved.Add(c.Id);
            string which = hybrid ? "P-cores" : "cores";
            string list = string.Join(" and ", top.Select(c => "CPU " + c.First));
            reason = haveTopInfo
                ? $"CPU 0/1 and the 2 top-ranked {which} ({list}), for the game's main and render threads."
                : $"CPU 0/1 and the next 2 {which} ({list}): Windows gives no core ranking here, so the ones games usually take first.";
        }

        var notes = new List<string>();
        // Intel LP-E island cores (Meteor / Lunar Lake) have no L3 of their own: they sit on the SoC
        // tile outside the ring bus. A device pinned there pays a cache-missing memory round trip on
        // every interrupt. They stay out of the candidate pool whenever L3-backed cores exist; they
        // only come back as a last resort, through the starvation fallback below.
        bool l3Backed = cores.Any(c => c.L3 >= 0);
        var l3Less = cores.Where(c => c.L3 < 0).ToList();
        var free = cores.Where(c => !reserved.Contains(c.Id) && !(l3Backed && c.L3 < 0)).ToList();
        if (l3Backed && l3Less.Count > 0)
            notes.Add($"{l3Less.Count} low-power E-core(s) without their own L3 (CPUs {CpuTopology.FormatCpus(l3Less.SelectMany(c => c.Threads))}) " +
                      "are left out of the plan: they sit off the ring bus, so a device pinned there pays a cache miss on every interrupt.");
        if (free.Count < 2 && reserved.Count > 1)
        {
            // Relax the reservation first, but keep the L3 rule: a 4-P-core Lunar Lake has only one
            // spare P-core, and dropping the rule there would put every device on the LP-E island.
            reserved = new HashSet<int> { core0.Id };
            free = cores.Where(c => c.Id != core0.Id && !(l3Backed && c.L3 < 0)).ToList();
            reason = core0.Threads.Count > 1
                ? "Only CPU 0/1: this CPU has too few cores to keep game cores free as well."
                : "Only CPU 0: this CPU has too few cores to keep game cores free as well.";
            // "its sibling" only exists when SMT does. On a no-SMT part the reservation is CPU 0 alone,
            // and the note has to match what was actually reserved.
            notes.Add(core0.Threads.Count > 1
                ? "Few cores: only CPU 0 and its sibling are kept free of devices."
                : "Few cores: only CPU 0 is kept free of devices.");

            if (free.Count == 0 && l3Backed && l3Less.Count > 0)
            {
                // Genuinely nothing else left: the L3-less cores are the only option.
                free = cores.Where(c => c.Id != core0.Id).ToList();
                notes.RemoveAll(n => n.Contains("without their own L3"));
                notes.Add("No L3-backed core is free, so the L3-less E-cores are used as well.");
            }
        }

        // Rank the free cores, best first.
        string rankingSource;
        List<PhysCore> ranked;
        if (bench is not null && free.All(c => bench.For(c.First) is not null))
        {
            ranked = RankByBenchmark(free.Select(c => (c.First, c.Sched)).ToList(), bench, schedVaries)
                .Select(cpu => free.First(c => c.First == cpu)).ToList();
            rankingSource = "Core benchmark, " + bench.When.ToString("g", CultureInfo.CurrentCulture) +
                            ": wake-up median 30%, workload speed 30% (minus time stolen by interrupts already there)" +
                            (schedVaries ? ", Windows' preferred-core rank 40%" : "") +
                            ". Differences smaller than the measurement noise count as ties. The wake-up tail is shown but not scored: it moved from core to core between runs.";
        }
        else
        {
            ranked = (schedVaries ? free.OrderByDescending(c => c.Sched).ThenBy(c => c.First) : free.OrderBy(c => c.First)).ToList();
            rankingSource = schedVaries
                ? "Estimated from Windows' preferred-core ranking. Run the core benchmark for a measured order."
                : "Estimated (lowest CPU number first). Run the core benchmark for a measured order.";
        }

        var candidates = ranked.Select((c, i) => new RankedCore(c.First, c.Id, i + 1, !hybrid || c.Eff == maxEff,
            Detail(c, bench, hybrid, maxEff))).ToList();
        // Which physical cores are P-cores, so the per-device note can describe the placement.
        var pCoreIds = hybrid ? cores.Where(c => c.Eff == maxEff).Select(c => c.Id).ToHashSet() : new HashSet<int>();

        // A CPU can have nothing to hand out: a hybrid with one P-core and only L3-less E-cores keeps
        // CPU 0 free and leaves the pool empty, because the relax branch above only runs when there is a
        // second reservation to relax. An empty pool is answered the way the impossible topologies above
        // are - no plan, with the reason shown in its place - because the assignment loop indexes it.
        if (candidates.Count == 0)
            return new AffinityPlan
            {
                Applicable = false,
                NotApplicableReason = $"No core is free for device interrupts: {CpuTopology.FormatCpus(core0.Threads)} stays reserved, " +
                                      "and every other core has no L3 of its own, so a device pinned there would pay a cache miss on every interrupt.",
            };

        var order = Order(devices, notes, candidates.Count);
        var assignments = Assign(order, candidates, cores, hybrid, keepValidPins, hybridPolicy, pCoreIds);
        if (assignments.Any(a => a.Kept))
            notes.Add($"{assignments.Count(a => a.Kept)} device(s) were already pinned to an allowed core and stay there (\"Keep pins that follow the rules\").");

        if (assignments.Any(a => a.Shared))
            notes.Add("More devices than free cores: the lowest-traffic devices share a core.");

        return new AffinityPlan
        {
            ReservedCpus = cores.Where(c => reserved.Contains(c.Id)).SelectMany(c => c.Threads).OrderBy(x => x).ToList(),
            ReservedReason = reason,
            DeviceCpus = assignments.SelectMany(a => a.MaskCpus).Distinct().OrderBy(x => x).ToList(),
            Candidates = candidates,
            Assignments = assignments,
            Notes = notes,
            RankingSource = rankingSource,
        };
    }

    /// <summary>
    /// Benchmark order, best first. The idle interrupt load is NOT scored: on a PC that already has
    /// pins it mostly measures the devices that are about to move. Each metric is scaled by at least
    /// its noise floor, so tiny differences can't decide the order on their own; ties fall back to
    /// Windows' preferred-core rank, then the lowest number.
    /// </summary>
    public static List<int> RankByBenchmark(List<(int Cpu, int Sched)> cores, BenchResult bench, bool useSched)
    {
        var rows = cores.Select(c => (c.Cpu, c.Sched, B: bench.For(c.Cpu)!)).ToList();
        double Norm(double v, IEnumerable<double> all, double floor)
        {
            var list = all.ToList();
            double lo = list.Min(), hi = list.Max();
            return (v - lo) / Math.Max(hi - lo, floor);
        }
        // The workload runs slower on a core that's busy with interrupts and DPCs right now (on a pinned PC:
        // the devices about to move). Take that stolen time back out, so the score is about the core itself.
        // An ETW run subtracts the exact kernel overlap; a legacy one keeps the counter-based estimate.
        double Speed(CoreScore b) => CoreBenchmark.AdjustSpeedMs(b.SpeedMs, b.EtwStolenSpeedUs, b.IsrPercent, b.DpcPercent);
        double meanSpeed = rows.Average(r => Speed(r.B));
        int maxSched = rows.Max(r => r.Sched);
        // Unmovable kernel time is the one kind a pin cannot take elsewhere, so a core that already
        // carries it is a worse home for a device. Only UnmovableDpcUsPerSec is scored: total DPC load
        // includes the movable devices this plan is about to move, and scoring it would feed the
        // ranking back into itself.
        bool scoreUnmovable = bench.EtwUsed && rows.Any(r => r.B.UnmovableDpcUsPerSec is > 0);
        double Score((int Cpu, int Sched, CoreScore B) r)
        {
            double s = 0.30 * Norm(r.B.WakeMedianUs, rows.Select(x => x.B.WakeMedianUs), 2.0)
                     + 0.30 * Norm(Speed(r.B), rows.Select(x => Speed(x.B)), meanSpeed * 0.02);
            if (useSched) s += 0.40 * Norm(maxSched - r.Sched, rows.Select(x => (double)(maxSched - x.Sched)), 2.0);
            if (scoreUnmovable && r.B.UnmovableDpcUsPerSec is > 0)
                s += 0.15 * Norm(r.B.UnmovableDpcUsPerSec.Value,
                    rows.Select(x => x.B.UnmovableDpcUsPerSec ?? 0), 50.0);
            return s;
        }
        return rows.OrderBy(r => Math.Round(Score(r), 3)).ThenByDescending(r => r.Sched).ThenBy(r => r.Cpu).Select(r => r.Cpu).ToList();
    }

    private static string Detail(PhysCore c, BenchResult? bench, bool hybrid, int maxEff)
    {
        var parts = new List<string>();
        if (hybrid) parts.Add(c.Eff == maxEff ? "P-core" : "E-core");
        if (bench?.For(c.First) is { } b)
        {
            parts.Add($"wake median {b.WakeMedianUs:0.0} µs, p95 {b.WakeP95Us:0.0} µs, speed {b.SpeedMs:0.0} ms, Windows rank {c.Sched}");
            // Only worth a label when the load is sustained: a one-off burst is not a reason to avoid a core.
            if (b.UnmovableDpcUsPerSec is > 10)
                parts.Add($"unmovable {b.UnmovableDpcUsPerSec:0} us/s");
        }
        else if (c.Sched > 0)
            parts.Add($"Windows rank {c.Sched}");
        return string.Join(", ", parts);
    }

    internal sealed record Want(PciDevice Device, DeviceRole Role, int Cores, string Reason);

    /// <summary>Spec step 4: the order devices get cores in.</summary>
    private static List<Want> Order(IReadOnlyList<PciDevice> devices, List<string> notes, int coreBudget)
    {
        var eligible = devices.Where(d => d.Kind is not (PciKind.Never or PciKind.Storage)).ToList();
        foreach (var d in eligible.Where(d => !d.Started || d.Problem != 0))
            notes.Add($"{d.Name}: {(d.Problem != 0 ? "has problem code " + d.Problem : "not running (disabled or no driver)")}, left alone.");
        eligible = eligible.Where(d => d.Started && d.Problem == 0).ToList();

        var want = new List<Want>();
        var taken = new HashSet<PciDevice>();
        string? escalatedHub = null;   // input controller that asked for a second core
        void Add(PciDevice d, DeviceRole r, string why, int n = 1)
        {
            if (!taken.Add(d)) return;
            want.Add(new Want(d, r, n, why));
        }

        // 1. Primary GPU(s): discrete GPUs first (or the integrated GPU when there is no discrete GPU).
        var gpus = eligible.Where(d => d.Kind == PciKind.Gpu).ToList();
        var discrete = gpus.Where(g => !g.IsIntegratedGpu).OrderByDescending(g => g.Attached.Monitors).ToList();
        foreach (var g in discrete)
            Add(g, DeviceRole.Gpu, "The graphics card: its interrupts arrive every frame and are the most latency-critical on the PC.");
        if (discrete.Count == 0)
            foreach (var g in gpus.Where(g => g.IsIntegratedGpu))
                Add(g, DeviceRole.Gpu, "The GPU: its interrupts arrive every frame and are the most latency-critical on the PC.");

        // Where the default playback device hangs is decided before the input controller's cores are
        // handed out: a USB DAC can sit on the same root hub as the mouse.
        var defaultAudio = eligible.FirstOrDefault(d => d.Attached.HasDefaultAudio);

        // 2. The USB controller with the mouse (then keyboard / game controller).
        // Placed before any secondary screen-driving iGPU so on 4-core Optimus laptops the mouse never shares with audio/network.
        var usb = eligible.Where(d => d.Kind == PciKind.UsbController).ToList();
        var input = usb.Where(u => u.Attached.Mice > 0).OrderByDescending(u => u.Attached.Mice).ThenByDescending(u => u.Attached.Keyboards).FirstOrDefault()
                    ?? usb.Where(u => u.Attached.Keyboards > 0 || u.Attached.GameControllers > 0)
                          .OrderByDescending(u => u.Attached.Keyboards + u.Attached.GameControllers).FirstOrDefault();
        if (input is not null)
        {
            bool carriesAudio = defaultAudio is not null &&
                string.Equals(defaultAudio.InstanceId, input.InstanceId, StringComparison.OrdinalIgnoreCase);
            if (carriesAudio)
            {
                // One root hub raises one interrupt for all of its ports, so the mouse and the DAC
                // already share an ISR. Per-port affinity doesn't exist, so the controller gets a
                // second core and the plan says plainly that only moving the DAC separates them.
                Add(input, DeviceRole.Input,
                    $"Carries your input devices ({input.Attached.Describe()}) and your default playback device on the same root hub. " +
                    "A root hub raises one interrupt for every port on it, so both streams arrive through the same ISR.", 2);
                escalatedHub = input.InstanceId;
                notes.Add($"{input.Name} carries both your mouse and your default playback device, so their interrupts share one ISR and no affinity setting can separate them. " +
                          "A second core is worth having here (it gives the scheduler room and costs no bandwidth), but only from spare cores. " +
                          "For a real split, move the USB DAC to a port on a different xHCI controller; the plan lists the other controllers below.");
            }
            else
            {
                Add(input, DeviceRole.Input, $"Has your input devices ({input.Attached.Describe()}). A 1-8 kHz mouse is a steady interrupt stream of its own.");
            }
        }

        // 2b. Secondary integrated GPU that drives the laptop panel alongside a discrete GPU.
        if (discrete.Count > 0)
            foreach (var g in gpus.Where(g => g.IsIntegratedGpu && g.Attached.Monitors > 0))
                Add(g, DeviceRole.Gpu, "The integrated GPU drives a screen, so it's on the frame path too.");

        // 3. The active audio path.
        if (defaultAudio is not null)
        {
            if (taken.Contains(defaultAudio))
                notes.Add($"Your default playback device is on {defaultAudio.Name}, which is already placed above.");
            else
                Add(defaultAudio, DeviceRole.Audio, "Carries your default playback device. Audio crackles when its DPCs have to wait.");
        }
        else
        {
            var audio = eligible.FirstOrDefault(d => d.Kind == PciKind.Audio && d.Attached.AudioEndpoints + d.Attached.AudioDevices > 0)
                        ?? eligible.FirstOrDefault(d => d.Kind == PciKind.GpuAudio && d.Attached.AudioEndpoints > 0);
            if (audio is not null)
                Add(audio, DeviceRole.Audio, "An audio controller with active outputs (the default playback device couldn't be read).");
        }

        // 4. The network adapter in use: RSS queues + MSI-X on the same 2 cores.
        var nics = eligible.Where(d => d.Kind is PciKind.Ethernet or PciKind.Wifi).ToList();
        var inUse = nics.FirstOrDefault(n => n.Kind == PciKind.Ethernet && n.Connected == true)
                    ?? nics.FirstOrDefault(n => n.Kind == PciKind.Wifi && n.Connected == true)
                    ?? nics.FirstOrDefault(n => n.Kind == PciKind.Ethernet && n.Connected is null);
        if (inUse is not null)
            Add(inUse, DeviceRole.Network,
                inUse.RssCapable
                    ? "The network adapter in use. Its receive queues (RSS) and its interrupts go to the same 2 cores, so packets are handled where they arrive."
                    : "The network adapter in use.",
                inUse.RssCapable ? 2 : 1);

        // 5. Every other USB controller, busiest-looking first, empty ones too.
        static int Weight(PciDevice u) => 4 * u.Attached.Mice + 3 * (u.Attached.Keyboards + u.Attached.GameControllers) +
                                          2 * Math.Sign(u.Attached.AudioDevices) + 2 * Math.Sign(u.Attached.Bluetooth) +
                                          Math.Sign(u.Attached.Network + u.Attached.Storage + u.Attached.Cameras + u.Attached.UsbDevices);
        foreach (var u in usb.OrderByDescending(Weight).ThenBy(u => u.InstanceId, StringComparer.OrdinalIgnoreCase))
            Add(u, DeviceRole.OtherUsb,
                !u.Attached.HasDevices
                    ? "A USB controller with nothing plugged in. Pinned anyway: on the author's desktop that still lowered the worst case."
                    : $"Another USB controller ({u.Attached.Describe()}).");

        // 6. Everything else that can take a pin.
        static int RestOrder(PciDevice d) => d.Kind switch
        {
            PciKind.Audio => 0,
            PciKind.GpuAudio => 1,
            PciKind.Ethernet => 2,
            PciKind.Wifi => 3,
            PciKind.UsbHostInterface => 4,
            PciKind.Capture => 5,
            _ => 6,
        };
        foreach (var d in eligible.Where(d => !taken.Contains(d)).OrderBy(RestOrder).ThenBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase))
        {
            string why = d.Kind switch
            {
                PciKind.GpuAudio => "The graphics card's HDMI/DP audio. Low traffic unless your speakers are on the monitor.",
                PciKind.Audio => "An audio controller that isn't your default output. Low traffic.",
                PciKind.Ethernet or PciKind.Wifi => "A network adapter that isn't in use. Low traffic.",
                PciKind.UsbHostInterface => "Thunderbolt / USB4 host interface. Low traffic.",
                PciKind.Capture => "A capture or video device.",
                PciKind.Gpu => "A GPU that doesn't drive a screen.",
                _ => "Low traffic.",
            };
            Add(d, DeviceRole.Rest, why);
        }
        // The network adapter's second core is the first luxury, not a right. It buys two RSS cores so a
        // queue batch and its interrupt share a core. On a small device pool that pair is better spent on the
        // GPU, the mouse controller and audio, each of which the game feels directly.
        int mandatoryCores = want.Where(w => w.Role is DeviceRole.Gpu or DeviceRole.Input or DeviceRole.Audio)
                                  .Sum(w => w.Cores);
        int nicIndex = want.FindIndex(w => w.Role == DeviceRole.Network);
        if (nicIndex >= 0 && want[nicIndex].Cores > 1 && coreBudget - mandatoryCores < 2)
        {
            want[nicIndex] = want[nicIndex] with { Cores = 1 };
            notes.Add($"{want[nicIndex].Device.Name} keeps one core: {coreBudget} device core(s) are free, and the GPU, the input controller and audio come first. One core still takes the adapter's interrupts off the game's cores.");
        }

        // Deferred on purpose: dropping an empty xHCI controller when the budget is spent frees a core, but
        // it also changes which device gets one - on the reference machine it pushed the NIC onto a
        // non-adjacent pair and the receive queues lost their cores. Doing it correctly means re-running the
        // assignment against a smaller pool, not trimming the want list afterwards.
        // A second core for the shared root hub is a want, not a right: if spending it would push
        // another device onto a shared core, the controller keeps one and the note says why. The
        // warning above still stands, and moving the DAC is the fix that costs nothing.
        int demand = want.Sum(w => w.Cores);
        if (escalatedHub is not null && demand > coreBudget)
        {
            int i = want.FindIndex(w => string.Equals(w.Device.InstanceId, escalatedHub, StringComparison.OrdinalIgnoreCase));
            if (i >= 0 && want[i].Cores > 1)
            {
                want[i] = want[i] with { Cores = 1 };
                notes.Add($"{want[i].Device.Name} keeps one core: {coreBudget} device core(s) are free and this plan needs {demand}. " +
                          "Move the USB DAC to another xHCI controller to separate the two interrupt streams instead, which costs nothing.");
            }
        }
        return want;
    }

    /// <summary>
    /// The RSS keywords for a network assignment: every logical processor of the target physical
    /// cores and nothing else. BaseProcNumber is the first LP, RssMaxProcNumber the last LP of the
    /// last core (inclusive), MaxRssProcessors the number of LPs in that span.
    /// </summary>
    /// <summary>
    /// Which kind of core a role should try first on a hybrid CPU, as the preferred-core predicate.
    /// <para>
    /// EcoresForNetAudio: only the GPU and the mouse controller want P-cores; everything else
    /// takes E-cores so the game keeps every spare P-core.
    /// PcoresWhenAvailable: same, except Audio and Network also prefer P-cores — they simply end up
    /// on E-cores when the game pool has already claimed the spares.
    /// BenchmarkDecides: nothing is preferred, so the measured ranking decides.
    /// </para>
    /// </summary>
    internal static Func<RankedCore, bool>? PreferredPredicate(DeviceRole role, HybridDevicePolicy policy) => policy switch
    {
        HybridDevicePolicy.EcoresForNetAudio => c => c.PerformanceCore == (role is DeviceRole.Gpu or DeviceRole.Input),
        HybridDevicePolicy.PcoresWhenAvailable =>
            role is DeviceRole.Gpu or DeviceRole.Input or DeviceRole.Audio or DeviceRole.Network
                ? c => c.PerformanceCore
                : c => !c.PerformanceCore,
        _ => null,
    };

    /// <summary>
    /// Narrows an RSS plan so it never covers a logical processor the interrupt mask excludes.
    /// <para>
    /// The keywords describe one contiguous range, and a mask need not be contiguous: a pin kept
    /// from an earlier run can name the first thread of two cores and leave their siblings free.
    /// Advertising the sibling anyway would put a receive queue on a CPU that never takes that
    /// queue's interrupt. Returns null when the range cannot be narrowed to anything, so the caller
    /// writes nothing rather than something misleading.
    /// </para>
    /// </summary>
    internal static RssPlan? Clamp(RssPlan rss, IEnumerable<int> maskCpus)
    {
        var allowed = maskCpus as HashSet<int> ?? maskCpus.ToHashSet();
        int span = Math.Max(1, rss.MaxProcNumber - rss.BaseProcNumber + 1);
        bool fits = true;
        for (int c = rss.BaseProcNumber; c < rss.BaseProcNumber + span; c++)
            if (!allowed.Contains(c)) { fits = false; break; }
        if (fits) return rss;

        int last = rss.BaseProcNumber;
        while (last <= rss.MaxProcNumber && allowed.Contains(last)) last++;
        last--;
        if (last < rss.BaseProcNumber) return null;

        // ThreadsPerCore must shrink with the span or the plan becomes internally impossible:
        // clamping a 2-core/4-LP plan to one LP used to leave NumProcessors=1 with ThreadsPerCore=2,
        // which Describe() rendered as "one logical processor ... 2 thread(s) per core".
        int num = last - rss.BaseProcNumber + 1;
        return rss with
        {
            MaxProcNumber = last,
            NumProcessors = num,
            ThreadsPerCore = Math.Max(1, Math.Min(rss.ThreadsPerCore, num)),
        };
    }

    internal static RssPlan? RssFor(Want w, int[] cpus, List<PhysCore> cores)
    {
        if (w.Role != DeviceRole.Network || cpus.Length == 0) return null;
        // A kept pin can name a second thread (LP 21). The RSS keywords speak in logical-processor
        // ranges, so anchor on each core's first thread: base=21/max=22 would span two cores.
        var firsts = cpus
            .Select(c => cores.FirstOrDefault(pc => pc.Threads.Contains(c)))
            .Where(pc => pc is not null)
            .Select(pc => pc!.First)
            .Distinct()
            .OrderBy(x => x)
            .ToArray();
        if (firsts.Length == 0) firsts = cpus.Distinct().OrderBy(x => x).ToArray();
        int threads = cores.FirstOrDefault(c => c.Threads.Contains(firsts[0]))?.Threads.Count ?? 1;
        if (threads < 1) threads = 1;
        return new RssPlan(firsts[0], firsts[^1] + threads - 1, firsts.Length * threads, threads);
    }

    /// <summary>
    /// Spells out which kind of core a device landed on and why, so a hybrid owner never has to
    /// guess why their NIC went to an E-core.
    /// </summary>
    internal static string HybridNote(int[] cpus, List<PhysCore> cores, HashSet<int> pCoreIds)
    {
        if (cpus.Length == 0) return "";
        var pCores = cpus.Where(c => cores.FirstOrDefault(pc => pc.Threads.Contains(c)) is { } pc2 &&
                                     pCoreIds.Contains(pc2.Id)).ToList();
        bool allP = pCores.Count == cpus.Length;
        bool allE = pCores.Count == 0;
        string lps = CpuTopology.FormatCpus(cpus);
        string where = allP ? $"Placed on P-core(s) (LP {lps})"
                     : allE ? $"Placed on E-core(s) (LP {lps})"
                     : $"Placed on CPUs {lps}";
        if (!allE) return where + ".";
        return where + " to keep P-cores free for game threads — switch 'Hybrid CPU placement' in Interrupts options " +
               "if you prefer P-cores or benchmark-only ranking.";
    }


    private static List<Assignment> Assign(List<Want> order, List<RankedCore> candidates, List<PhysCore> cores, bool hybrid, bool keepValidPins, HybridDevicePolicy hybridPolicy, HashSet<int> pCoreIds)
    {
        var free = candidates.ToList(); // best first
        var used = new Dictionary<int, List<DeviceRole>>();
        var usedDevs = new Dictionary<int, List<PciDevice>>();
        var result = new List<Assignment>();
        // Physical order of every core (reserved ones too): RSS uses BaseProcNumber..MaxProcNumber
        // across logical processors, so a 2-core RSS pair must be two consecutive physical cores
        // with no other core's logical threads sitting numerically between them.
        var physOrder = cores.OrderBy(c => c.First).Select(c => c.First).ToList();
        bool ConsecutiveRssPair(int cpuA, int cpuB)
        {
            if (cpuB <= cpuA) return false;
            if (physOrder.IndexOf(cpuB) != physOrder.IndexOf(cpuA) + 1) return false;
            int coreA = cores.First(c => c.First == cpuA).Id;
            return !cores.Any(c => c.Id != coreA && c.Threads.Any(t => t > cpuA && t < cpuB));
        }

        // Pins that already follow the rules stay where they are (most important device first wins a core).
        var kept = new Dictionary<Want, int[]>();
        if (keepValidPins)
        {
            var allowedFirst = candidates.Select(c => c.Cpu).ToHashSet();
            int? AllowedCoreFirst(int cpu)
            {
                if (allowedFirst.Contains(cpu)) return cpu;
                var pc = cores.FirstOrDefault(c => c.Threads.Contains(cpu));
                return pc is not null && allowedFirst.Contains(pc.First) ? pc.First : null;
            }
            var taken = new HashSet<int>();
            foreach (var w in order)
            {
                if (w.Device.ExistingMask is not ulong m || m == 0) continue;
                var cpus = Enumerable.Range(0, 64).Where(i => (m & (1UL << i)) != 0).ToArray();
                var physCpus = cpus.Select(AllowedCoreFirst).ToArray();
                bool ok = cpus.Length <= w.Cores && physCpus.All(p => p is not null) &&
                          physCpus.Select(p => p!.Value).Distinct().Count() == cpus.Length &&
                          !physCpus.Any(p => taken.Contains(p!.Value));
                if (ok && cpus.Length == 2) ok = ConsecutiveRssPair(cpus[0], cpus[1]);
                if (hybrid && ok && w.Role is DeviceRole.Gpu or DeviceRole.Input)
                    ok = physCpus.All(p => candidates.First(x => x.Cpu == p!.Value).PerformanceCore);
                if (!ok) continue;
                kept[w] = cpus;
                foreach (int? p in physCpus)
                {
                    taken.Add(p!.Value);
                    free.RemoveAll(x => x.Cpu == p.Value);
                }
            }
        }

        IEnumerable<RankedCore> Preferred(DeviceRole r)
        {
            if (!hybrid) return free;
            var wants = PreferredPredicate(r, hybridPolicy);
            if (wants is null) return free;   // BenchmarkDecides: the measured order stands
            return free.Where(wants).Concat(free.Where(c => !wants(c)));
        }

        foreach (var w in order)
        {
            if (kept.TryGetValue(w, out var keptCpus))
            {
                foreach (int c in keptCpus)
                {
                    int coreFirst = cores.FirstOrDefault(pc => pc.Threads.Contains(c))?.First ?? c;
                    if (!used.TryGetValue(coreFirst, out var kl)) used[coreFirst] = kl = new List<DeviceRole>();
                    kl.Add(w.Role);
                    if (!usedDevs.TryGetValue(coreFirst, out var kd)) usedDevs[coreFirst] = kd = new List<PciDevice>();
                    kd.Add(w.Device);
                }
                // "Already pinned here, kept." was appended to every kept row: the row label already
                // ends "(kept)" and the plan notes already count them, so it was one boolean stated
                // three times across seven rows. The reason differs per device, so only it stays.
                string keptReason = w.Reason +
                                    (hybrid ? " " + HybridNote(keptCpus, cores, pCoreIds) : "");
                result.Add(new Assignment { Device = w.Device, Role = w.Role, Cpus = keptCpus, Kept = true, Rss = RssFor(w, keptCpus, cores), Reason = keptReason });
                continue;
            }

            int[]? cpus = null;
            if (w.Cores == 2)
            {
                // The best pair of free, physically adjacent cores (by the worse rank of the two).
                var pref = Preferred(w.Role).ToList();
                var pair = pref
                    .SelectMany(a => pref.Where(b => ConsecutiveRssPair(a.Cpu, b.Cpu))
                        .Select(b => (A: a, B: b)))
                    .Where(p => !hybrid || p.A.PerformanceCore == p.B.PerformanceCore)
                    .OrderBy(p => pref.IndexOf(p.A) + pref.IndexOf(p.B))
                    .ThenBy(p => p.A.Cpu)
                    .FirstOrDefault();
                if (pair.A is not null) cpus = new[] { pair.A.Cpu, pair.B.Cpu };
            }
            if (cpus is null && Preferred(w.Role).FirstOrDefault() is { } one) cpus = new[] { one.Cpu };

            bool shared = false;
            if (cpus is null)
            {
                // Out of free cores: share the core whose most important device matters least
                // (so never the primary GPU's or the mouse's core while another exists), then the emptiest, then the worst-ranked.
                // A secondary integrated GPU (when a discrete GPU is also present) is treated as more shareable than Input (score 2).
                bool hasDiscreteGpu = order.Any(o => o.Role == DeviceRole.Gpu && !o.Device.IsIntegratedGpu);
                int SharePriority(int cpu) => used[cpu].Select((r, idx) =>
                    r == DeviceRole.Gpu && hasDiscreteGpu && usedDevs[cpu][idx].IsIntegratedGpu ? 2 : (int)r).Min();
                shared = true;
                int pick = candidates
                    .Where(c => used.ContainsKey(c.Cpu))
                    .OrderByDescending(c => SharePriority(c.Cpu))
                    .ThenBy(c => used[c.Cpu].Count)
                    .ThenByDescending(c => c.Rank)
                    .Select(c => c.Cpu)
                    .DefaultIfEmpty(candidates[^1].Cpu)
                    .First();
                cpus = new[] { pick };
            }

            foreach (int c in cpus)
            {
                free.RemoveAll(x => x.Cpu == c);
                if (!used.TryGetValue(c, out var l)) used[c] = l = new List<DeviceRole>();
                l.Add(w.Role);
                if (!usedDevs.TryGetValue(c, out var dl)) usedDevs[c] = dl = new List<PciDevice>();
                dl.Add(w.Device);
            }
            string reason = hybrid ? w.Reason + " " + HybridNote(cpus, cores, pCoreIds) : w.Reason;
            result.Add(new Assignment { Device = w.Device, Role = w.Role, Cpus = cpus, Shared = shared, Rss = RssFor(w, cpus, cores), Reason = reason });
        }
        return result;
    }
}