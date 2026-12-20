namespace Testwalk.Batching;

/// <summary>How many batches run at once, and why that many: the reason is printed on the tier's line.</summary>
public sealed record SlotPlan(int Slots, string Why);

/// <summary>
/// The slot count of a run: the one the command line or the tier names (<c>--slots</c>, <c>slots</c>), else half the
/// cores this process may use (<see cref="Environment.ProcessorCount"/>, which follows an affinity mask, a cgroup's
/// CPU limit and <c>DOTNET_PROCESSOR_COUNT</c>), at least one. A batch's tool is itself parallel (xUnit runs its
/// collections side by side), so a slot is counted as two cores.
/// </summary>
public static class SlotCount
{
    /// <summary>The cores one slot is counted as.</summary>
    public const int CoresPerSlot = 2;

    /// <summary>The most slots a tier runs, whatever the host offers.</summary>
    public const int Max = 64;

    public static SlotPlan Resolve(int? configured, int cores)
    {
        if (configured is { } n) return new(Math.Clamp(n, 1, Max), $"{n} configured");
        var slots = Math.Clamp(cores / CoresPerSlot, 1, Max);
        return new(slots, $"{cores} cores, {CoresPerSlot} a slot");
    }
}
