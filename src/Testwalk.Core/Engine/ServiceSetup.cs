using System.Collections.Immutable;
using System.Globalization;
using Npgsql;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// The run's per-run services on this host's shared ones: its Postgres database and its Keycloak
/// realm, made side by side after the builds and before the first tier, for the services the
/// chosen tiers need (and those the warm server's command and environment name, when a tier needs
/// it). Each fills <see cref="RunValues"/> with its placeholders, env contract variables and
/// secrets. Its wall clock is setup; a template build (the migrations, once per schema change) is
/// timed and shown but not charged to it, since it is the schema's cost, not the run's.
/// </summary>
public static class ServiceSetup
{
    /// <summary>The host services <paramref name="tiers"/> need provisioned, Postgres before Keycloak.</summary>
    public static ImmutableArray<TestService> Needed(TestPlan plan, IEnumerable<TestTier> tiers)
    {
        var chosen = tiers.ToArray();
        var needed = chosen.SelectMany(t => t.Needs).ToHashSet();
        if (needed.Contains(TestService.Serve) && plan.Serve is { } serve)
        {
            foreach (var arg in serve.Command.Argv.Concat(serve.Environment.Select(e => e.Value)))
                needed.UnionWith(TestPlanFile.ServicesNamedBy(arg));
        }
        return [.. new[] { TestService.Postgres, TestService.Keycloak }.Where(needed.Contains)];
    }

    /// <summary>The host service <paramref name="needed"/> runs on, from the file; null when this host has none at the plan's major.</summary>
    public static HostService? HostFor(TestPlan plan, TestService needed, ImmutableArray<HostService> services) => needed switch
    {
        TestService.Postgres => services.FirstOrDefault(s => s.Kind == HostServiceKind.Postgres && s.Major == plan.Postgres!.Major),
        TestService.Keycloak => services.FirstOrDefault(s => s.Kind == HostServiceKind.Keycloak && s.Major == plan.Keycloak!.Major),
        _ => throw new ArgumentOutOfRangeException(nameof(needed), needed, "not a host service"),
    };

    /// <summary>
    /// Provisions what the request's tiers need; null when they need no host service. The command
    /// has already refused, as missing, a run whose host lacks one of them.
    /// </summary>
    public static async Task<SetupVerdict?> ProvisionAsync(TestRunRequest request, string run, RunLedger ledger, LedgeredProcesses processes,
        RunValues values, TimeProvider time, CancellationToken ct)
    {
        var needed = Needed(request.Plan, request.Tiers);
        if (needed.IsEmpty) return null;
        var services = request.HostServices.IsDefault ? [] : request.HostServices;
        var steps = needed.Select(service =>
        {
            var host = HostFor(request.Plan, service, services)
                ?? throw new InvalidOperationException($"{TestPlanFile.NameOf(service)} is needed and this host has none, which the command refuses before a run");
            return service == TestService.Postgres
                ? PostgresAsync(request.Plan.Postgres!, new RunPostgres(host, request.Plan.Postgres!, run, request.Repo, ledger, time), host, run, processes, values, time, ct)
                : KeycloakAsync(new RunRealm(host, request.Plan.Keycloak!, run, request.Repo, ledger), host, values, time, ct);
        }).ToArray();
        var done = await Task.WhenAll(steps);
        var result = done.Select(s => s.Result).FirstOrDefault(r => r is not CheckResult.Pass) ?? CheckResult.Pass.Clean;
        // Side by side, so the setup is the slower of them.
        return new SetupVerdict("services", string.Join("; ", done.Select(s => s.Detail)), done.Max(s => s.Wall), result);
    }

    /// <summary>
    /// Which host service <paramref name="tier"/> needs no longer answers its admin's login, and how it does not; null when
    /// each does. Asked when a test has failed: without its service a test says nothing of the change.
    /// </summary>
    public static async Task<string?> GoneAsync(TestPlan plan, TestTier tier, ImmutableArray<HostService> services, CancellationToken ct)
    {
        foreach (var needed in Needed(plan, [tier]))
        {
            var host = HostFor(plan, needed, services)!;
            try
            {
                await ServicesCommand.ProveAdminAsync(host, ct);
            }
            catch (PostgresException e) when (e.SqlState != PostgresErrorCodes.CannotConnectNow)
            {
                // An answer all the same (too many clients: the tests' own doing), unless it is stopping or starting.
            }
            catch (Exception e) when (e is KeycloakException or HttpRequestException or NpgsqlException)
            {
                return $"{host.Name} on {HostService.Host}:{host.Port} has gone: {e.Message}";
            }
        }
        return null;
    }

    private sealed record Step(string Detail, TimeSpan Wall, CheckResult Result);

    private static async Task<Step> PostgresAsync(PostgresPlan plan, RunPostgres postgres, HostService host, string run, LedgeredProcesses processes, RunValues values,
        TimeProvider time, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        try
        {
            var (template, owner, app) = await postgres.ProvisionAsync(
                (placeholders, variables) => processes.RunAsync("postgres migrate",
                    [.. plan.Migrate.Argv.Select(a => TierCommand.Replace(a, placeholders))],
                    new Dictionary<string, string>(variables, StringComparer.Ordinal) { [RunLedger.RunVariable] = run }, ct),
                (name, value) => values.Hold(new RunSecret(name, value)), ct);
            var (pgPlaceholders, pgVariables) = postgres.Values(owner, app);
            values.Provide(TestService.Postgres, pgPlaceholders, pgVariables);
            var wall = time.GetElapsedTime(started) - template.BuildWall;
            var from = template.Built
                ? $"from {template.Name}, built now (migrations {TierJudge.Seconds(template.BuildWall)}, not setup)"
                : $"from {template.Name}";
            var housekeeping = template.Housekeeping is { } said ? $" ({said})" : "";
            return new Step($"{host.Name} {postgres.Database} {from} {TierJudge.Seconds(wall)}{housekeeping}", wall, CheckResult.Pass.Clean);
        }
        catch (MigrationFailedException e)
        {
            return Failed(host, time, started, new CheckResult.Fail([new Finding("migrate", e.Message,
                "fix the migrations; they run once per change to the files `schema` names, and the template is made only when they exit 0")]));
        }
        catch (CheckToolMissingException e)
        {
            return Failed(host, time, started, new CheckResult.Missing($"postgres migrate: {e.Message}"));
        }
        catch (Exception e) when (e is CheckUnreadableException or NpgsqlException)
        {
            return Failed(host, time, started, new CheckResult.Unreadable($"{host.Name} on {HostService.Host}:{host.Port}: {e.Message}"));
        }
    }

    private static async Task<Step> KeycloakAsync(RunRealm realm, HostService host, RunValues values, TimeProvider time, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        try
        {
            var (clientId, clientSecret, users) = await realm.ProvisionAsync((name, value) => values.Hold(new RunSecret(name, value)), ct);
            var (placeholders, variables) = realm.Values(clientId, clientSecret, users);
            values.Provide(TestService.Keycloak, placeholders, variables);
            var wall = time.GetElapsedTime(started);
            return new Step(string.Create(CultureInfo.InvariantCulture,
                $"{host.Name} realm {realm.Realm}, client {clientId}, {users.Count} users {TierJudge.Seconds(wall)}"), wall, CheckResult.Pass.Clean);
        }
        catch (Exception e) when (e is CheckUnreadableException or KeycloakException or HttpRequestException)
        {
            return Failed(host, time, started, new CheckResult.Unreadable($"{host.Name} on {HostService.Host}:{host.Port}: {e.Message}"));
        }
    }

    private static Step Failed(HostService host, TimeProvider time, long started, CheckResult result) =>
        new($"{host.Name} failed", time.GetElapsedTime(started), result);
}
