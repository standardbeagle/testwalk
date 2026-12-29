using System.Globalization;

namespace Testwalk.Engine;

/// <summary>
/// The host's CPU load over one tier's measure: the share of its wall clock during which some task
/// on the host waited for a CPU (<see cref="Stall"/>, held to 0..<see cref="MaxStall"/>), and the
/// factor a time measured under it is stretched by, <c>1 / (1 - stall)</c>. A tier's time lines
/// are scaled by <see cref="Factor"/> before they are judged (<see cref="TierJudge"/>).
/// </summary>
public sealed record HostLoad(double Stall, double Factor)
{
    /// <summary>
    /// The most stall a measure is credited with: past it the factor runs to infinity and would
    /// excuse any time, so a host stalled nearly always still judges against 20 times the line.
    /// </summary>
    public const double MaxStall = 0.95;

    /// <summary>The load between two readings of <see cref="CpuPressure"/> over <paramref name="wall"/>; null when either was unreadable.</summary>
    public static HostLoad? Over(TimeSpan? before, TimeSpan? after, TimeSpan wall)
    {
        if (before is not { } start || after is not { } end) return null;
        var stall = wall <= TimeSpan.Zero ? 0 : Math.Clamp((end - start).TotalSeconds / wall.TotalSeconds, 0, MaxStall);
        return new HostLoad(stall, 1 / (1 - stall));
    }

    /// <summary>The stall between two readings, none when either was unreadable: what a wait inside a measure takes out of it.</summary>
    public static TimeSpan Stalled(TimeSpan? before, TimeSpan? after) =>
        before is { } start && after is { } end && end > start ? end - start : TimeSpan.Zero;

    /// <summary>The load as the runner's lines print it: <c>load 1.43 (stall 30%)</c>, or <c>load unmeasured</c>.</summary>
    public static string Describe(HostLoad? load) => load is { } l
        ? string.Create(CultureInfo.InvariantCulture, $"load {l.Factor:0.00} (stall {l.Stall:0%})")
        : "load unmeasured";
}

/// <summary>
/// The one sensor of the host's CPU load: the kernel's pressure stall information,
/// <c>/proc/pressure/cpu</c>, whose <c>some</c> line's <c>total=</c> is the microseconds, summed
/// since boot, during which at least one runnable task waited for a CPU. A reading that cannot be
/// taken (a kernel without PSI, or one booted <c>psi=0</c>) is null, and the runner judges times
/// on that host as warnings only, saying the load went unmeasured; no other sensor stands in.
/// </summary>
public interface ICpuPressure
{
    /// <summary>The <c>some</c> stall total so far, or null when this host does not report one.</summary>
    TimeSpan? SomeTotal();
}

/// <summary>A system that measures no stall, macOS and Windows: every load is unmeasured.</summary>
public sealed class NoCpuPressure : ICpuPressure
{
    public TimeSpan? SomeTotal() => null;
}

/// <summary>The host's own <c>/proc/pressure/cpu</c>.</summary>
public sealed class CpuPressure(string path = CpuPressure.ProcPath) : ICpuPressure
{
    public const string ProcPath = "/proc/pressure/cpu";

    public TimeSpan? SomeTotal()
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException)
        {
            // Absent without CONFIG_PSI; EOPNOTSUPP to a read when booted psi=0.
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        return ParseSomeTotal(text);
    }

    /// <summary>
    /// The <c>some</c> line's <c>total=</c> of a pressure file's text. Text that has no such line is
    /// a kernel this reader does not know, thrown rather than read as no load.
    /// </summary>
    public static TimeSpan ParseSomeTotal(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith("some ", StringComparison.Ordinal)) continue;
            foreach (var field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (field.StartsWith("total=", StringComparison.Ordinal)
                    && long.TryParse(field.AsSpan("total=".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var micros))
                    return TimeSpan.FromMicroseconds(micros);
            }
        }
        throw new FormatException($"{ProcPath} has no 'some ... total=<microseconds>' line: {text.Trim()}");
    }
}
