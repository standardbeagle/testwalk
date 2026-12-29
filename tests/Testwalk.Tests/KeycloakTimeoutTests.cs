using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>
/// A Keycloak that stops answering while a run uses it: the run ends with its summary, keeps the realm it could not drop in
/// its ledger, and never blames the service's silence on the tests.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class KeycloakTimeoutTests
{
    private const string Plan = "keycloak \"26\" {\n  realm \"tests/realm.json\"\n}\n";

    // One test per batch. "held" says it runs, waits until the test lets it go on, and fails. A file "early-fails" fails the
    // first test, "passes-first" has "held" report a pass before, and "mute" has it report nothing.
    private const string Driver = """
        import json, os, sys, time
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"]})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": i} for i in ["early", "held", "late"]]})
            elif op == "run":
                for i in req["ids"]:
                    with open("order.txt", "a") as f: f.write(i + "\n")
                    if i == "held":
                        if os.path.exists("passes-first"): send({"id": rid, "op": "event", "test": i, "outcome": "pass", "seconds": 0.01})
                        open("holding", "w").close()
                        while not os.path.exists("go"): time.sleep(0.01)
                    if i == "held" and os.path.exists("mute"): continue
                    fails = i == "held" or i == "early" and os.path.exists("early-fails")
                    ev = {"id": rid, "op": "event", "test": i, "outcome": "fail" if fails else "pass", "seconds": 0.01}
                    if fails: ev["message"] = "no sign-in"
                    send(ev)
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    private static RunnerGround Ground(string plan, params HostService[] services)
    {
        var ground = RunnerGround.Create(plan);
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), [.. services]);
        ground.Write("tests/realm.json", RealmExports.App().ToJsonString());
        return ground;
    }

    [Fact]
    public async Task A_run_whose_keycloak_never_answers_at_teardown_ends_with_its_summary_and_the_realm_in_the_ledger()
    {
        using var keycloak = new FakeKeycloak();
        using var ground = Ground(Plan + RunnerGround.Tier("auth", "  needs \"keycloak\"\n"), keycloak.Service);
        ground.Cases("auth", "a passed 0.01");
        ground.HoldTier("auth");
        var held = await ground.UntilHeld("auth", ground.Run());
        var realm = Assert.Single(keycloak.Realms);

        keycloak.Silent = true;
        var run = await held.Release();

        // A leak, as any survivor of the teardown is.
        Assert.True(run.Exit == CheckExitCodes.Fail, run.ToString());
        Assert.Contains(run.Messages(), m => m.Contains($"realm {realm} on 127.0.0.1:{keycloak.Service.Port}", StringComparison.Ordinal)
            && m.Contains("no answer", StringComparison.Ordinal));
        Assert.Contains("1 tiers", run.Stderr);
        Assert.Contains(realm, File.ReadAllText(Assert.Single(Directory.GetFiles(ground.Ledgers, "*.json"))));
    }

    // A Keycloak's restart outlasted the held run's 60 s; its tier was gone, and the release waited for a reader until the job's limit.
    [Fact]
    public async Task A_held_run_that_was_stopped_is_released_with_nobody_left_to_read_it()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("auth"));
        ground.Cases("auth", "a passed 0.01");
        ground.HoldTier("auth");
        using var stop = new CancellationTokenSource();
        var held = await ground.UntilHeld("auth", ground.RunUntil(stop.Token));
        await stop.CancelAsync();
        await held.Run;

        // Off this thread: opening a FIFO blocks the one that opens it.
        var run = await Task.Run(held.Release).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(run.Exit == CheckExitCodes.Unreadable, run.ToString());
        Assert.Contains("the run was stopped", run.ToString());
    }

    [Fact]
    public async Task A_cancellation_the_caller_asked_for_stays_a_cancellation()
    {
        using var keycloak = new FakeKeycloak { Silent = true };
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new KeycloakAdmin(keycloak.Service).RealmExistsAsync("app", stop.Token));
    }

    [Theory]
    [InlineData("reports-its-failure")]
    [InlineData("passes-first")]
    [InlineData("mute")]
    public async Task A_driver_tier_whose_keycloak_has_gone_ends_at_the_next_failure_naming_it_and_blames_no_test(string held)
    {
        using var keycloak = new FakeKeycloak();
        using var ground = Ground(Plan + "tier \"e2e\" {\n  driver-command \"python3\" \"driver.py\"\n  needs \"keycloak\"\n}\n", keycloak.Service);
        ground.Write("driver.py", Driver);
        ground.Write(held, "");
        var running = ground.Run();
        await HoldingAsync(ground, running);

        keycloak.Dispose();
        ground.Write("go", "");
        var run = await running;

        Assert.True(run.Exit == CheckExitCodes.Unreadable, run.ToString());
        Assert.Equal("unreadable", run.Result);
        Assert.Contains($"keycloak 26 on 127.0.0.1:{keycloak.Service.Port} has gone", run.Stdout);
        Assert.Contains("2 of its tests without a result", run.Stdout);
        Assert.Contains("is still there after the run's teardown", run.Json.GetProperty("reason").GetString());
        Assert.Empty(run.Events);
        Assert.Equal(["early", "held"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Single(Directory.GetFiles(ground.Ledgers, "*.json"));
    }

    [Fact]
    public async Task A_failure_from_before_the_keycloak_went_still_fails_the_run()
    {
        using var keycloak = new FakeKeycloak();
        using var ground = Ground(Plan + "tier \"e2e\" {\n  driver-command \"python3\" \"driver.py\"\n  needs \"keycloak\"\n  flake-retries 0\n}\n", keycloak.Service);
        ground.Write("driver.py", Driver);
        ground.Write("early-fails", "");
        var running = ground.Run();
        await HoldingAsync(ground, running);

        keycloak.Dispose();
        ground.Write("go", "");
        var run = await running;

        Assert.True(run.Exit == CheckExitCodes.Fail, run.ToString());
        Assert.Contains(run.Messages(), m => m.Contains("early failed", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Messages(), m => m.Contains("held failed", StringComparison.Ordinal));
        Assert.Contains("has gone", run.Stderr);
    }

    [Fact]
    public async Task A_postgres_that_refuses_the_login_has_answered_and_one_nobody_listens_at_has_gone()
    {
        var plan = TestPlanFile.Read("postgres \"18\" {\n  schema \"db\"\n  migrate \"true\"\n  app-role \"app\"\n}\n" + RunnerGround.Tier("db", "  needs \"postgres\"\n"));
        var postgres = await SharedTestServices.Postgres();

        Assert.Null(await ServiceSetup.GoneAsync(plan, plan.Tiers[0], [postgres with { AdminPassword = "not-its-password" }], CancellationToken.None));
        var gone = await ServiceSetup.GoneAsync(plan, plan.Tiers[0], [postgres with { Port = Runs.LoopbackPort.Pick() }], CancellationToken.None);

        Assert.Contains("postgres 18 on 127.0.0.1", gone);
    }

    [Fact]
    public async Task A_driver_tier_s_failure_while_its_keycloak_answers_is_the_test_s()
    {
        using var keycloak = new FakeKeycloak();
        using var ground = Ground(Plan + "tier \"e2e\" {\n  driver-command \"python3\" \"driver.py\"\n  needs \"keycloak\"\n}\n", keycloak.Service);
        ground.Write("driver.py", Driver);
        ground.Write("go", "");

        var run = await ground.Run();

        Assert.True(run.Exit == CheckExitCodes.Fail, run.ToString());
        Assert.Contains(run.Messages(), m => m.Contains("held failed", StringComparison.Ordinal));
        Assert.Contains("late", ground.Read("order.txt"));
        Assert.Empty(keycloak.Realms);
    }

    [Fact]
    public async Task A_command_tier_that_fails_with_its_keycloak_gone_is_unreadable_naming_it()
    {
        using var keycloak = new FakeKeycloak();
        using var ground = Ground(Plan + RunnerGround.Tier("auth", "  needs \"keycloak\"\n"), keycloak.Service);
        ground.Cases("auth", "a failed 0.01");
        ground.HoldTier("auth");
        var held = await ground.UntilHeld("auth", ground.Run());

        keycloak.Dispose();
        var run = await held.Release();

        Assert.True(run.Exit == CheckExitCodes.Unreadable, run.ToString());
        Assert.Contains($"keycloak 26 on 127.0.0.1:{keycloak.Service.Port} has gone", run.Stdout);
    }

    private static async Task HoldingAsync(RunnerGround ground, Task<RunnerOutput> running)
    {
        while (!ground.Exists("holding"))
        {
            Assert.False(running.IsCompleted, running.IsCompleted ? (await running).ToString() : "");
            await Task.Delay(10);
        }
    }
}
