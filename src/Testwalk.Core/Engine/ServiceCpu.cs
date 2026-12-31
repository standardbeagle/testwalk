using System.Collections.Immutable;
using System.Globalization;

namespace Testwalk.Engine;

/// <summary>
/// The CPU limit of a shared test service. Every run on the host shares the service, so its limit follows the machine: a quarter
/// of the cores docker has, at least two. The owner's own number is <c>cpus</c> in the services file (<see cref="HostService.Cpus"/>).
/// </summary>
public static class ServiceCpu
{
    /// <summary>The limit on a machine of <paramref name="cores"/>; never more than it has, which docker refuses.</summary>
    public static int LimitFor(int cores) => Math.Min(cores, Math.Max(2, cores / 4));

    /// <summary>The limit <paramref name="service"/> is made with. The cores are the docker daemon's: a run's own may be fewer.</summary>
    public static async Task<int> LimitOfAsync(DockerCli docker, HostService service, CancellationToken ct) =>
        service.Cpus ?? LimitFor(await docker.CoresAsync(ct));

    /// <summary>
    /// Whether an existing container limited to <paramref name="current"/> CPUs (0: not limited) takes <paramref name="limit"/>. The
    /// machine's share only raises: a higher limit was set by hand. One the services file names holds in both directions.
    /// </summary>
    public static bool Changes(decimal current, int limit, bool named) => named ? current != limit : current > 0 && current < limit;

    /// <summary>The <c>docker update</c> options that give <paramref name="service"/>'s existing container its limit; none when it has it.</summary>
    public static async Task<ImmutableArray<string>> UpdateOptionsAsync(DockerCli docker, HostService service, CancellationToken ct)
    {
        var limit = await LimitOfAsync(docker, service, ct);
        return Changes(await docker.CpuLimitAsync(service.Container, ct), limit, service.Cpus is not null)
            ? ["--cpus", limit.ToString(CultureInfo.InvariantCulture)]
            : [];
    }

    /// <summary>How <c>services status</c> says a limit.</summary>
    public static string Said(decimal limit) => limit switch
    {
        0 => "no CPU limit",
        1 => "1 CPU",
        _ => string.Create(CultureInfo.InvariantCulture, $"{limit:0.##} CPUs"),
    };

    public static string Percent(double share) => string.Create(CultureInfo.InvariantCulture, $"{share * 100:0.#}%");
}

/// <summary>
/// The scheduler's time slices in which a container wanted to run since it started, and those in which it was stopped at its CPU
/// limit: <c>nr_periods</c> and <c>nr_throttled</c> of its cgroup's <c>cpu.stat</c>.
/// </summary>
public readonly record struct CpuSlices(long Periods, long Throttled)
{
    /// <summary>The counts in <paramref name="cpuStat"/>; null when it has none.</summary>
    public static CpuSlices? Parse(string cpuStat)
    {
        return Count("nr_periods") is { } periods && Count("nr_throttled") is { } throttled ? new(periods, throttled) : null;

        long? Count(string name) => cpuStat.Split('\n').Select(l => l.Split(' ')).FirstOrDefault(l => l.Length == 2 && l[0] == name) is { } line
            && long.TryParse(line[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
    }

    /// <summary>The share throttled after <paramref name="start"/>; null when there was no slice, or the container started anew and counts from zero.</summary>
    public double? ShareSince(CpuSlices start) => Periods > start.Periods && Throttled >= start.Throttled
        ? (double)(Throttled - start.Throttled) / (Periods - start.Periods)
        : null;
}

/// <summary>What the CPU limit of the services one run uses held back while it ran, from their counts at its start and its end.</summary>
public sealed class ServiceThrottling
{
    /// <summary>The share of throttled slices above which a run says so.</summary>
    public const double Line = 0.1;

    // Asked beside a run's verdict, which must not wait for a docker that hangs.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly DockerCli _docker;
    private readonly string _servicesFile;
    private readonly ImmutableArray<(string Container, CpuSlices Slices)> _start;

    private ServiceThrottling(DockerCli docker, string servicesFile, ImmutableArray<(string, CpuSlices)> start) =>
        (_docker, _servicesFile, _start) = (docker, servicesFile, start);

    /// <summary>Reads the counts of <paramref name="containers"/>, which run; one whose counts cannot be read is left out.</summary>
    public static async Task<ServiceThrottling> StartAsync(DockerCli docker, string servicesFile, IEnumerable<string> containers) =>
        new(docker, servicesFile, await ReadAsync(docker, containers));

    /// <summary>One sentence for each service throttled in more than <see cref="Line"/> of its slices since the start.</summary>
    public async Task<ImmutableArray<string>> WarningsAsync()
    {
        var end = await ReadAsync(_docker, _start.Select(s => s.Container));
        return [.. from s in _start
                   join e in end on s.Container equals e.Container
                   let share = e.Slices.ShareSince(s.Slices)
                   where share > Line
                   select $"{s.Container} was throttled in {ServiceCpu.Percent(share.Value)} of its time slices during this run, which slows every run that uses it; "
                       + $"`testwalk services status` shows its CPU limit, `cpus` in {_servicesFile} sets another"];
    }

    private static async Task<ImmutableArray<(string Container, CpuSlices Slices)>> ReadAsync(DockerCli docker, IEnumerable<string> containers)
    {
        using var bound = new CancellationTokenSource(Patience);
        var read = await Task.WhenAll(containers.Select(async c =>
        {
            try
            {
                return (Container: c, Slices: await docker.CpuSlicesAsync(c, bound.Token));
            }
            catch (Exception e) when (e is DockerException or OperationCanceledException)
            {
                return (c, null);
            }
        }));
        return [.. from r in read where r.Slices is not null select (r.Container, r.Slices!.Value)];
    }
}
