namespace Testwalk.Batching;

/// <summary>How many batches run at once, and why that many: the reason is printed on the tier's line.</summary>
public sealed record SlotPlan(int Slots, string Why);

/// <summary>
/// What one slot is counted as, and what a batch of a group nobody has measured is booked with. A driver tier's batch runs a test tool that is itself parallel (xUnit runs its
/// collections side by side): two cores. A models tier's batch is one statewalk process and its driver, which step
/// one scenario at a time: one core.
/// </summary>
public sealed record SlotCost(double Cores, int MemMb)
{
    /// <summary>The least a batch is booked with, however little its tests do: its driver and its tool start, and wait, too.</summary>
    public static SlotCost Least { get; } = new(0.1, 128);

    /// <summary>A group that keeps less than this much of a core busy mostly waits.</summary>
    public const double MostlyWaits = 0.2;

    public static SlotCost Driver { get; } = new(2, 1024);

    public static SlotCost Model { get; } = new(1, 768);
}

/// <summary>
/// The slot count of a run: the one the command line or the tier names (<c>--slots</c>, <c>slots</c>), else half the
/// cores this process may use (<see cref="Environment.ProcessorCount"/>, which follows an affinity mask, a cgroup's
/// CPU limit and <c>DOTNET_PROCESSOR_COUNT</c>), at least one. A batch's tool is itself parallel (xUnit runs its
/// collections side by side), so a slot is counted as two cores.
/// </summary>
public static class SlotCount
{
    /// <summary>The most slots a tier runs, whatever the host offers.</summary>
    public const int Max = 64;

    public static SlotPlan Resolve(int? configured, int cores, SlotCost? cost = null)
    {
        var per = (cost ?? SlotCost.Driver).Cores;
        if (configured is { } n) return new(Math.Clamp(n, 1, Max), $"{n} configured");
        var slots = Math.Clamp((int)(cores / per), 1, Max);
        return new(slots, $"{cores} cores, {per} a slot");
    }
}
