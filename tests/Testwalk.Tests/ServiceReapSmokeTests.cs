using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Engine;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// The built <c>worktrack test</c>, SIGKILLed while its tier runs on a database and a realm of its
/// own: the next start's reap drops both and the roles, from the ledger alone. One test, for the
/// smoke tier: it starts the built binary, on the host's shared Postgres and Keycloak.
/// </summary>
[Trait("Tier", "Smoke")]
[Trait("Service", "keycloak")]
public sealed class ServiceReapSmokeTests
{
    private const string Plan = """
        postgres "18" {
          migrate "true"
          schema "realm.json"
          app-role "it_app"
        }
        keycloak "26" {
          realm "realm.json"
        }
        tier "both" {
          needs "postgres" "keycloak"
          run "sh" "tests.sh" "{reports}"
          reports "junit"
        }
        """;

    [Fact]
    public async Task A_killed_runner_s_database_roles_and_realm_are_reaped_by_the_next_run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var ground = RunnerGround.Create(Plan);
        await SharedTestServices.Serve(ground);
        ground.Write("realm.json", RealmExports.App().ToJsonString());
        ground.Cases("both", "a passed 0.01");
        ground.CommitAll(nameof(ServiceReapSmokeTests));
        ground.HoldTier("both");

        await using var runner = WorktrackProcess.Start("runner", [],
            new Dictionary<string, string> { ["HOME"] = ground.Home, [TestRun.ReportsVariable] = ground.Caller }, ground.Repo);
        var exited = runner.Exited(deadline.Token);
        var held = await ground.UntilHeld("both", exited.ContinueWith(t => new RunnerOutput(t.Result, "", runner.Tail()), TaskScheduler.Default));
        var run = held.Env["WORKTRACK_TEST_RUN"];

        runner.SignalAlone(ProcFs.SigKill);
        await exited;
        await held.Release();

        var admin = PostgresAdmin.Admin(await SharedTestServices.Postgres());
        var keycloak = new KeycloakAdmin(await SharedTestServices.Keycloak());
        Assert.True(await PostgresAdmin.DatabaseExistsAsync(admin, $"wtt_{run}", deadline.Token), "the kill took the database with it; nothing is left to reap");
        Assert.True(await keycloak.RealmExistsAsync($"wtt-{run}", deadline.Token));

        var reap = await ground.Run("reap");

        Assert.True(reap.Exit == 0, reap.ToString());
        Assert.Contains("whose runner is gone", reap.Stderr);
        Assert.False(await PostgresAdmin.DatabaseExistsAsync(admin, $"wtt_{run}", deadline.Token));
        Assert.False(await PostgresAdmin.RoleExistsAsync(admin, $"wtt_{run}_owner", deadline.Token));
        Assert.False(await PostgresAdmin.RoleExistsAsync(admin, $"wtt_{run}_app", deadline.Token));
        Assert.False(await keycloak.RealmExistsAsync($"wtt-{run}", deadline.Token));
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }
}
