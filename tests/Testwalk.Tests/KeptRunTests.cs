using System.Text.Json;
using Testwalk.Config;
using Testwalk.Reports;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

/// <summary>
/// A real run of a driver tier, stopped while one of its tests waits, and gone on from: what had passed is not run again,
/// everything is in the report, and the run says what it did not run.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class KeptRunTests
{
    // t0 waits while the file `hold` is there; `bad` fails while the file `broken` is there. Every run request notes its ids.
    // What `inputs-<test>` holds is what the driver names as that test's inputs.
    private const string Driver = """
        import json, os, sys, time
        assert not os.environ.get("TMAN_RESTART")
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        def inputs(i):
            return open("out/inputs-" + i).read() if os.path.exists("out/inputs-" + i) else None
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run", "parallel"]})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": i, "repeats": i == TWICE, "inputs": inputs(i)} for i in ["t0", "t1", "t2", "t3", "t4", "bad"]]})
            elif op == "run":
                with open("out/runs", "a") as f:
                    f.write(" ".join(req["ids"]) + "\n")
                for i in req["ids"]:
                    if i == TWICE: send({"id": rid, "op": "event", "test": i, "outcome": "pass", "seconds": 0.01})
                    while i in ("t0", TWICE) and os.path.exists("out/hold"): time.sleep(0.02)
                    if i == "bad" and os.path.exists("out/broken"):
                        send({"id": rid, "op": "event", "test": i, "outcome": "fail", "seconds": 0.01, "message": "broke"})
                    else:
                        send({"id": rid, "op": "event", "test": i, "outcome": "pass", "seconds": 0.01})
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    private static readonly string[] All = ["bad", "t0", "t1", "t2", "t3", "t4"];

    // `twice`: a test that is reported two times, and waits like t0 between them.
    private static RunnerGround Ground(string twice = "", string build = "")
    {
        var ground = RunnerGround.Create(build + "tier \"unit\" {\n  driver-command \"python3\" \"driver.py\"\n  flake-retries 0\n}\n");
        ground.Write("driver.py", Driver.Replace("TWICE", $"\"{twice}\""));
        ground.Write(".gitignore", "out/\n");
        ground.CommitAll("kept-runs");
        ground.Write("out/hold", "");
        ground.Write("out/broken", "");
        return ground;
    }

    private static string[] Ran(RunnerGround ground) =>
        ground.Exists("out/runs") ? [.. ground.Read("out/runs").Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)] : [];

    // Runs until every other test was asked for, stops the run as a signal does, and returns what its notes name.
    private static async Task<string[]> StopHalfWay(RunnerGround ground, string slots = "2")
    {
        using var stop = new CancellationTokenSource();
        var run = ground.RunUntil(stop.Token, "--slots", slots);
        for (var i = 0; i < 1500 && Ran(ground).Length < All.Length && !run.IsCompleted; i++) await Task.Delay(20);
        Assert.Equal(All, Ran(ground));
        await stop.CancelAsync();
        var output = await run;
        Assert.True(output.Exit != 0, output.ToString());
        File.Delete(Path.Combine(ground.Repo, "out/runs"));
        File.Delete(Path.Combine(ground.Repo, "out/hold"));
        return Notes(ground);
    }

    private static string[] Notes(RunnerGround ground) =>
        [.. Directory.GetFiles(KeptResults.DirectoryUnder(ground.Home)).SelectMany(File.ReadAllLines)
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("test").GetString()!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_stopped_run_is_gone_on_from_and_nothing_proved_is_run_again()
    {
        using var ground = Ground();
        var proved = await StopHalfWay(ground);
        // The last one asked for may not have answered yet; a test that waits or failed is never proved.
        Assert.True(proved.Length >= 3, string.Join(' ', proved));
        Assert.DoesNotContain("t0", proved);
        Assert.DoesNotContain("bad", proved);
        File.Delete(Path.Combine(ground.Repo, "out/broken"));
        var told = new ToldStatus();
        ground.Terminal = told;

        var output = await ground.Run("--slots", "2", "--resume");

        Assert.True(output.Exit == 0, output.ToString());
        // What was kept is in the total and has its result from the start.
        Assert.Equal(Enumerable.Range(proved.Length, All.Length - proved.Length + 1).Select(n => $"{n}/{All.Length}"), told.Counts("unit"));
        Assert.Equal(All.Except(proved), Ran(ground));
        Assert.Equal(All.Length, TestRun.TestsRun(TestReport.Junit, ground.Caller));
        Assert.Contains($"{proved.Length} of its tests passed in a run of the same inputs that was cut short", output.ToString());
        Assert.Contains("kept: passed in run", string.Concat(Directory.GetFiles(ground.Caller, "*.xml", SearchOption.AllDirectories).Select(File.ReadAllText)));
        Assert.Empty(Notes(ground));

        // That run came to its end, so the next one runs everything.
        File.Delete(Path.Combine(ground.Repo, "out/runs"));
        Assert.Equal(0, (await ground.Run("--slots", "2", "--resume")).Exit);
        Assert.Equal(All, Ran(ground));
    }

    // A run that is killed outright has no moment to write anything, so what a piece proved has to be there before the next begins.
    [Fact]
    public async Task What_a_piece_proved_is_on_disk_when_the_next_piece_begins()
    {
        using var ground = Ground("t4");
        using var stop = new CancellationTokenSource();
        var run = ground.RunUntil(stop.Token, "--slots", "2");
        // t0 waits in one slot, so the other took t1, t2, t3 and then t4, which waits too.
        await RoomRunTests.Until(run, () => Ran(ground).Contains("t4"));

        using var cat = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cat",
            Directory.GetFiles(KeptResults.DirectoryUnder(ground.Home))) { RedirectStandardOutput = true })!;     // the run holds the file
        var noted = await cat.StandardOutput.ReadToEndAsync();
        await stop.CancelAsync();
        await run;

        Assert.Equal(["t1", "t2", "t3"], noted.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("test").GetString()!).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_counts_say_how_much_was_taken_over_whether_the_run_passes_or_fails(bool passes)
    {
        using var ground = Ground();
        var proved = await StopHalfWay(ground);
        if (passes) File.Delete(Path.Combine(ground.Repo, "out/broken"));

        var output = await ground.Run("--slots", "2", "--resume");

        Assert.Equal(passes ? "pass" : "fail", output.Result);
        var tests = output.Json.GetProperty("tests");
        // Each test once, whichever start ran it.
        Assert.Equal((passes ? 6 : 5, passes ? 0 : 1), (tests.GetProperty("passed").GetInt32(), tests.GetProperty("failed").GetInt32()));
        Assert.Equal(proved.Length, tests.GetProperty("kept").GetInt32());
        Assert.Equal(proved.Length, tests.GetProperty("tiers").GetProperty("unit").GetProperty("kept").GetInt32());
        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement;
        Assert.Equal(proved.Length, summary.GetProperty("tiers")[0].GetProperty("kept").GetInt32());
    }

    [Fact]
    public async Task A_resumed_run_counts_its_failure_times_from_its_own_start()
    {
        using var ground = Ground(build: "build \"sh\" \"-c\" \"echo 103 > out/clock\"\n");
        Assert.NotEmpty(await StopHalfWay(ground));
        ground.Write("out/clock", "100");

        var output = await ground.Run(new FileClock(Path.Combine(ground.Repo, "out/clock")), "--slots", "2", "--resume");

        Assert.Equal("fail", output.Result);
        var tests = output.Json.GetProperty("tests");
        Assert.True(tests.GetProperty("kept").GetInt32() > 0, output.ToString());
        Assert.Equal((3, 3), (tests.GetProperty("firstFailureSeconds").GetDouble(), tests.GetProperty("lastFailureSeconds").GetDouble()));
    }

    [Fact]
    public async Task A_run_its_scheduler_starts_again_goes_on_without_being_asked_to()
    {
        using var ground = Ground();
        var proved = await StopHalfWay(ground);
        Assert.NotEmpty(proved);
        File.Delete(Path.Combine(ground.Repo, "out/broken"));
        ground.Restart = "1";

        var output = await ground.Run("--slots", "2");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(All.Except(proved), Ran(ground));
        Assert.Equal(All.Length, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Fact]
    public async Task A_test_stopped_between_its_two_reports_is_not_proved()
    {
        using var ground = Ground("t1");
        var proved = await StopHalfWay(ground, "3");
        Assert.Contains("t2", proved);
        Assert.DoesNotContain("t1", proved);
        File.Delete(Path.Combine(ground.Repo, "out/broken"));

        Assert.Equal(0, (await ground.Run("--slots", "2", "--resume")).Exit);

        Assert.Contains("t1", Ran(ground));
    }

    [Fact]
    public async Task A_proved_test_whose_driver_names_other_inputs_now_runs_again_and_the_others_do_not()
    {
        using var ground = Ground();
        foreach (var test in new[] { "t1", "t2", "t3" }) ground.Write($"out/inputs-{test}", "one");
        var proved = await StopHalfWay(ground);
        // The last one asked for may not have answered yet.
        Assert.True(proved.Length >= 3, string.Join(' ', proved));
        Assert.Contains("t1", proved);
        Assert.Contains("t3", proved);
        File.Delete(Path.Combine(ground.Repo, "out/broken"));
        ground.Write("out/inputs-t1", "two");                         // others
        File.Delete(Path.Combine(ground.Repo, "out/inputs-t2"));      // named then, not now
        ground.Write("out/inputs-t4", "one");                         // named now, not then

        var output = await ground.Run("--slots", "2", "--resume");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["bad", "t0", "t1", "t2", "t4"], Ran(ground));      // all but t3
        Assert.Equal(All.Length, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Theory]
    [InlineData("not asked for")]
    [InlineData("another tree")]
    [InlineData("another selection")]
    public async Task Everything_runs_when_it_is_not_the_same_run_again(string why)
    {
        using var ground = Ground();
        Assert.NotEmpty(await StopHalfWay(ground));
        File.Delete(Path.Combine(ground.Repo, "out/broken"));
        if (why == "another tree") ground.Write("new.txt", "x");

        var output = await ground.Run(["--slots", "2", .. why == "not asked for" ? Array.Empty<string>() : ["--resume"],
            .. why == "another selection" ? ["--select", "t", "bad"] : Array.Empty<string>()]);

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(All, Ran(ground));
        Assert.DoesNotContain("cut short, and were not run again", output.ToString());
    }

    [Fact]
    public async Task A_run_that_ends_red_leaves_nothing_to_go_on_from()
    {
        using var ground = Ground();
        File.Delete(Path.Combine(ground.Repo, "out/hold"));

        Assert.NotEqual(0, (await ground.Run("--slots", "2")).Exit);

        Assert.Empty(Notes(ground));
    }
}
