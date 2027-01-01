using System.Collections.Immutable;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// The host's shared services (its services file) for one run: whether this host has those some tiers need, and, once they are
/// started, this run's use of them, until it is disposed (<see cref="ServiceLease"/>). What a run makes on them is
/// <see cref="ServiceSetup"/>'s.
/// </summary>
public sealed class RunServices(TestPlan plan, ImmutableArray<HostService> services, string servicesFile, string home,
    Func<string, string?> environment, TextWriter stderr) : IDisposable
{
    private ServiceLease? _lease;

    /// <summary>What the CPU limits of the services that were started hold back from then on; null when none was.</summary>
    public ServiceThrottling? Throttling { get; private set; }

    /// <summary>The first service <paramref name="tiers"/> need that this host does not have; null when it has each.</summary>
    public CheckResult? Missing(IEnumerable<TestTier> tiers)
    {
        foreach (var service in ServiceSetup.Needed(plan, tiers))
        {
            if (ServiceSetup.HostFor(plan, service, services) is not null) continue;
            var major = service == TestService.Postgres ? plan.Postgres!.Major : plan.Keycloak!.Major;
            return new CheckResult.Missing(
                $"this host has no {TestPlanFile.NameOf(service)} {major} test service ({servicesFile} names none); run `{ServicesCommand.UpCommand}`");
        }
        return null;
    }

    /// <summary>
    /// Starts those <paramref name="tiers"/> need; null, or why one could not be started. A shared service stopped because nothing used it
    /// is started now, and the run waits for its health check rather than failing its tiers on a refused connection. Without docker, or for
    /// a container the file names but docker does not have, nothing is started and the run goes on (its setup then names the service that
    /// does not answer). Called once, for tiers of which none is <see cref="Missing"/>.
    /// </summary>
    public async Task<CheckResult?> StartAsync(IEnumerable<TestTier> tiers, CancellationToken ct)
    {
        var needed = ServiceSetup.Needed(plan, tiers).Select(s => ServiceSetup.HostFor(plan, s, services)!).ToArray();
        if (needed.Length == 0 || DockerCli.Find(environment("PATH")) is not { } docker) return null;
        _lease = new ServiceLease(docker, ServiceLease.DirectoryUnder(home), needed.Select(s => s.Container));
        try
        {
            var (started, absent) = await ServicesCommand.StartStoppedAsync(docker, _lease, needed, ct);
            foreach (var container in started) await stderr.WriteLineAsync($"testwalk: started {container}, which was stopped; it is healthy");
            foreach (var container in absent)
                await stderr.WriteLineAsync($"testwalk: {servicesFile} names {container}, which docker does not have; `{ServicesCommand.UpCommand}` makes it");
            Throttling = await ServiceThrottling.StartAsync(docker, servicesFile, needed.Select(s => s.Container).Except(absent));
            return null;
        }
        catch (Exception e) when (e is DockerException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return new CheckResult.Unreadable($"a test service this run needs could not be started: {e.Message}");
        }
    }

    public void Dispose() => _lease?.Dispose();
}
