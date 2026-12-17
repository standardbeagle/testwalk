using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// Which realms <see cref="RunRealmSweep"/> removes: a run's realm no ledger names whose run started
/// over a day ago, and nothing else. Each case changes one of those from a realm that is removed,
/// so dropping any one condition from the rule fails exactly the case that holds it.
/// </summary>
[Trait("Tier", "Unit")]
public sealed class RunRealmSweepTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);

    private static string RunStartedAgo(TimeSpan ago) => Ulid.NewUlid(Now - ago).ToString().ToLowerInvariant();

    private static readonly HashSet<string> NoLedgers = new(StringComparer.Ordinal);

    [Fact]
    public void A_realm_of_a_run_no_ledger_names_that_started_over_a_day_ago_is_removed()
    {
        var realm = $"wtt-{RunStartedAgo(TimeSpan.FromDays(2))}";

        Assert.Equal(realm, Assert.Single(RunRealmSweep.Stale([realm], NoLedgers, Now)));
    }

    [Fact]
    public void A_realm_of_a_run_that_started_within_the_day_is_kept_ledger_or_not()
    {
        var realm = $"wtt-{RunStartedAgo(RunRealmSweep.MinimumAge - TimeSpan.FromMinutes(1))}";

        Assert.Empty(RunRealmSweep.Stale([realm], NoLedgers, Now));
    }

    [Fact]
    public void A_realm_whose_run_a_ledger_names_is_left_to_the_ledger_however_old()
    {
        var run = RunStartedAgo(TimeSpan.FromDays(30));

        Assert.Empty(RunRealmSweep.Stale([$"wtt-{run}"], new HashSet<string>(StringComparer.Ordinal) { run }, Now));
    }

    [Theory]
    [InlineData("master")]
    [InlineData("app")]
    [InlineData("wtt-not-a-run-id")]
    [InlineData("wtt-01M8ZN02H004VXNY1RF7ABDABH")]
    [InlineData("app-01m8zn02h004vxny1rf7abdabh")]
    public void A_realm_not_named_as_a_run_s_is_never_removed(string realm)
    {
        Assert.Empty(RunRealmSweep.Stale([realm], NoLedgers, Now));
    }

    [Fact]
    public void The_runs_ledgered_are_the_ledger_files_names()
    {
        var directory = Directory.CreateTempSubdirectory("worktrack-realm-sweep-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "01m8zn02h004vxny1rf7abdabh.json"), "{}");
            File.WriteAllText(Path.Combine(directory, "01m8zn02h004vxny1rf7abdabh.json.tmp"), "{}");

            Assert.Equal("01m8zn02h004vxny1rf7abdabh", Assert.Single(RunRealmSweep.LedgeredRuns(directory)));
            Assert.Empty(RunRealmSweep.LedgeredRuns(Path.Combine(directory, "absent")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

/// <summary>The sweep against a Keycloak on the wire: a silent one is bounded by the sweep's deadline.</summary>
[Trait("Tier", "Integration")]
public sealed class RunRealmSweepDeadlineTests
{
    /// <summary>
    /// A Keycloak that takes the connection and never answers (overloaded, or a port a firewall holds open) is reported
    /// within the sweep's deadline, never left to hold the run for the HTTP client's 100 s or fail it.
    /// </summary>
    [Fact]
    public async Task A_keycloak_that_never_answers_is_reported_within_the_deadline_and_the_sweep_goes_on()
    {
        var port = Testwalk.Runs.LoopbackPort.Pick();
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        silent.Start();
        try
        {
            var keycloak = new HostService(HostServiceKind.Keycloak, "26", "silent", port, "admin", "unused");

            var swept = await RunRealmSweep.SweepAsync(Path.Combine(Path.GetTempPath(), $"no-ledgers-{Guid.NewGuid():N}"), [keycloak], DateTimeOffset.UnixEpoch,
                CancellationToken.None, TimeSpan.FromMilliseconds(300));

            var failed = Assert.Single(swept);
            Assert.Equal(("*", port, "it did not answer within 0.3 s"), (failed.Realm, failed.Port, failed.Failure));
        }
        finally
        {
            silent.Stop();
        }
    }
}
