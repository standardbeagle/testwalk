using System.Diagnostics;
using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>
/// The built tool's <c>--reached</c> run, told to stop (SIGTERM) at each moment of it: it ends what it started, says what it left, and exits
/// with its code for a stop within the 10 s a scheduler gives it before a SIGKILL. A run that tman cancelled aborted with a core dump instead:
/// tman had removed the run's temporary directory as soon as the script around testwalk was dead, and testwalk, ending its driver, read the
/// driver's stderr from a file in there.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class StoppedRunTests
{
    /// <summary>tman's grace is 10 s; a loaded host has the rest.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(8);

    // Says who is there (itself, a child, and whoever started it, when that one says so), and stays.
    private const string Hold = "sleep 300 &\necho \"$$ $! $1\" > pids.new\nmv pids.new pids\nwait\n";

    // `driver.py <op> [parallel]` holds at that request.
    private const string Driver = """
        import json, os, subprocess, sys
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == sys.argv[1]: subprocess.run(["sh", "hold.sh", str(os.getpid())])
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"] + sys.argv[2:]})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": "a"}, {"id": "b"}]})
            elif op == "bye":
                break
        """;

    private const string Tests = "tier \"unit\" {\n  driver-command \"python3\" \"driver.py\" \"run\"\n}\n";

    private static readonly Dictionary<string, string> Plans = new()
    {
        ["build"] = "build \"sh\" \"hold.sh\"\n" + Tests,
        ["server start"] = "setup-budget \"100s\"\nserve \"sh\" \"hold.sh\" {\n  ready \"/health\"\n  ready-every \"50ms\"\n  stop-grace \"5s\"\n}\n"
            + "tier \"unit\" {\n  driver-command \"python3\" \"driver.py\" \"run\"\n  needs \"serve\"\n}\n",
        ["driver start"] = "tier \"unit\" {\n  driver-command \"python3\" \"driver.py\" \"hello\"\n}\n",
        ["tests"] = Tests,
        ["tests in parallel"] = "tier \"unit\" {\n  driver-command \"python3\" \"driver.py\" \"run\" \"parallel\"\n}\n",
        ["tier of one command"] = "tier \"unit\" {\n  run \"sh\" \"hold.sh\"\n  reports \"none\"\n}\n",
    };

    public static TheoryData<string, bool> Moments()
    {
        var moments = new TheoryData<string, bool>();
        foreach (var moment in Plans.Keys)
        {
            moments.Add(moment, false);
            moments.Add(moment, true);
        }
        return moments;
    }

    [LinuxTheory]
    [MemberData(nameof(Moments))]
    public async Task A_run_stopped_at_any_moment_ends_what_it_started_and_says_so(string moment, bool temporaryDirectoryGone)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var ground = Ground(Plans[moment]);
        await using var run = Start(ground);
        await Until(() => ground.Exists("pids"), run, limit.Token);
        int[] pids = [.. ground.Read("pids").Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];

        if (temporaryDirectoryGone) Directory.Delete(Temporary(ground), recursive: true);
        await StopAsync(run, CheckExitCodes.Unreadable, limit.Token);

        Assert.Contains(run.Lines, l => l.StartsWith('{') && l.Contains("the run was stopped (SIGINT or SIGTERM)", StringComparison.Ordinal));
        Assert.All(pids, pid => Assert.True(RunnerGround.Ended(pid), $"{pid} still runs:\n{run.Tail()}"));
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    [LinuxFact]
    public async Task A_run_stopped_in_its_teardown_does_not_wait_for_a_silent_service_and_names_what_it_left_there()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var keycloak = new FakeKeycloak();
        using var ground = KeycloakGround(keycloak);
        await using var run = Start(ground);
        await Until(() => ground.Exists("held"), run, limit.Token);
        var realm = Assert.Single(keycloak.Realms);
        keycloak.Silent = true;
        ground.Write("go", "");
        await keycloak.LeftWaiting.WaitAsync(limit.Token);

        await StopAsync(run, CheckExitCodes.Unreadable, limit.Token);

        Assert.Contains(run.Lines, l => l.StartsWith('{') && l.Contains($"realm {realm}", StringComparison.Ordinal) && l.Contains("testwalk reap", StringComparison.Ordinal));
        Assert.Contains(realm, File.ReadAllText(Assert.Single(Directory.GetFiles(ground.Ledgers, "*.json"))));
    }

    [LinuxFact]
    public async Task A_run_stopped_while_it_sweeps_what_others_left_does_not_wait_for_a_silent_service()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var keycloak = new FakeKeycloak { Silent = true };
        using var ground = KeycloakGround(keycloak);
        await using var run = Start(ground);
        await keycloak.LeftWaiting.WaitAsync(limit.Token);

        await StopAsync(run, CheckCli.StoppedExit, limit.Token);

        Assert.Contains(run.Lines, l => l.Contains("stopped (SIGINT or SIGTERM)", StringComparison.Ordinal));
    }

    private static string Temporary(RunnerGround ground) => Path.Combine(ground.Root, "tmp");

    private static RunnerGround Ground(string plan)
    {
        var ground = RunnerGround.Create(plan);
        Directory.CreateDirectory(Temporary(ground));
        ground.Write("hold.sh", Hold);
        ground.Write("driver.py", Driver);
        ground.CommitAll("stopped");
        ground.Write("notes.md", "changed");
        return ground;
    }

    private static RunnerGround KeycloakGround(FakeKeycloak keycloak)
    {
        var ground = Ground("keycloak \"26\" {\n  realm \"realm.json\"\n}\n"
            + "tier \"auth\" {\n  run \"sh\" \"auth.sh\"\n  reports \"none\"\n  needs \"keycloak\"\n}\n");
        ground.Write("auth.sh", ": > held\nwhile [ ! -f go ]; do sleep 0.02; done\n");
        ground.Write("realm.json", RealmExports.App().ToJsonString());
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), [keycloak.Service]);
        return ground;
    }

    private static WorktrackProcess Start(RunnerGround ground) => WorktrackProcess.Start("testwalk", ["--reached", "--base", "HEAD"], new Dictionary<string, string>
    {
        ["HOME"] = ground.Home,
        ["TMPDIR"] = Temporary(ground),
        ["TESTWALK_TMAN"] = "off",
        ["TESTWALK_CHECKS"] = "off",
        [TestRun.ReportsVariable] = ground.Caller,
    }, ground.Repo);

    private static async Task Until(Func<bool> there, WorktrackProcess run, CancellationToken ct)
    {
        var ended = run.Exited(ct);
        while (!there())
        {
            Assert.False(ended.IsCompleted, $"the run ended before it was stopped:\n{run.Tail()}");
            await Task.Delay(20, ct);
        }
    }

    private static async Task StopAsync(WorktrackProcess run, int expected, CancellationToken ct)
    {
        var since = Stopwatch.StartNew();
        var exit = await run.Stop(ct);
        var took = since.Elapsed;

        Assert.True(exit == expected, $"exit {exit}, not {expected}:\n{run.Tail()}");
        Assert.DoesNotContain(run.Lines, l => l.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase));
        Assert.True(took < Grace, $"it took {took.TotalSeconds:0.0} s to stop:\n{run.Tail()}");
    }
}
