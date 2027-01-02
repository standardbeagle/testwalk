using System.Text.Json;
using Testwalk.Engine;
using Testwalk.Reports;
using Testwalk.Config;

namespace Testwalk.Tests;

/// <summary>
/// A driver tier end to end in this process: a real plan file, a driver (a small Python program speaking the
/// protocol) started through the ledger, failure-first order from the history the run before left.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class DriverTierTests
{
    // The fake driver: tests.json names each test's outcome (pass, fail, skip, flaky: fails once, then passes);
    // it appends every id it runs to order.txt, one run request per line.
    private const string Driver = """
        import json, os, sys
        spec = json.load(open("tests.json"))
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run", "graph"] + spec.get("capabilities", [])})
            elif op == "list":
                with open("listed.txt", "a") as f: f.write("listed\n")
                send({"id": rid, "op": "list", "tests": [{"id": t["id"], "file": t.get("file"), "group": t.get("group")} for t in spec["tests"]]})
            elif op == "graph":
                send({"id": rid, "op": "graph", "related": spec.get("related", [])})
            elif op == "run":
                with open("order.txt", "a") as f: f.write(" ".join(req["ids"]) + "\n")
                for i in req["ids"]:
                    t = next(t for t in spec["tests"] if t["id"] == i)
                    out = t["outcome"]
                    if out == "flaky":
                        mark = "flaky-" + i
                        out = "pass" if os.path.exists(mark) else "fail"
                        open(mark, "w").close()
                    if out == "silent": continue
                    ev = {"id": rid, "op": "event", "test": i, "outcome": out, "seconds": t.get("seconds", 0.01)}
                    if out == "fail": ev["message"] = i + " broke"
                    if out == "skip" and t.get("why"): ev["message"] = t["why"]
                    if t.get("final") and out == "fail": ev["final"] = True
                    send(ev)
                    if t.get("beside") and out == "pass": send({"id": rid, "op": "event", "test": t["beside"], "outcome": "fail", "message": "a race", "final": True})
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    private static RunnerGround Ground(string tests, string tierBody = "")
    {
        var ground = RunnerGround.Create($"tier \"unit\" {{\n  driver-command \"python3\" \"driver.py\"\n{tierBody}}}\n");
        ground.Write("driver.py", Driver);
        ground.Write("tests.json", tests);
        return ground;
    }

    [Fact]
    public async Task A_driver_tier_passes_counts_its_tests_and_hands_junit_to_the_caller()
    {
        using var ground = Ground("""{"tests":[{"id":"a","outcome":"pass"},{"id":"b","outcome":"pass"},{"id":"c","outcome":"skip","why":"caught beside a race"}]}""");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal("pass", output.Result);
        Assert.Contains("driver fake 1: 3 tests listed, 3 to run", output.Stderr);
        Assert.Contains(Directory.EnumerateFiles(ground.Caller, "*.xml", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("<skipped message=\"caught beside a race\"", StringComparison.Ordinal));
        Assert.Equal(2, TestRun.TestsRun(TestReport.Junit, ground.Caller));
        Assert.Empty(output.Events);
    }

    [Fact]
    public async Task A_failure_is_told_at_once_on_stdout_and_stderr_with_its_repro_and_fails_the_run()
    {
        using var ground = Ground("""{"tests":[{"id":"good","outcome":"pass"},{"id":"bad","outcome":"fail"}]}""", "  flake-retries 0\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal("fail", output.Result);
        var e = Assert.Single(output.Events);
        Assert.Equal("testwalk.event/1", e.GetProperty("schema").GetString());
        Assert.Equal("fail", e.GetProperty("event").GetString());
        Assert.Equal("bad", e.GetProperty("test").GetString());
        Assert.Equal("testwalk --tier unit --select bad", e.GetProperty("repro").GetString());
        Assert.Contains("FAIL unit bad (0.01 s): bad broke — repro: testwalk --tier unit --select bad", output.Stderr);
        Assert.Contains(output.Messages(), m => m.Contains("bad failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_test_that_fails_then_passes_alone_is_a_flake_disclosed_and_remembered()
    {
        using var ground = Ground("""{"tests":[{"id":"steady","outcome":"pass"},{"id":"wobbly","outcome":"flaky"}]}""");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["fail", "flake"], output.Events.Select(e => e.GetProperty("event").GetString()));
        Assert.Contains("wobbly is flaky", string.Join('\n', output.Messages("disclosed")));
        Assert.Equal("wobbly", ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);

        var history = await ground.Run("history", "--json");
        var wobbly = JsonDocument.Parse(history.Stdout).RootElement.GetProperty("tests").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "wobbly");
        Assert.True(wobbly.GetProperty("flaky").GetBoolean());
    }

    // A race: run alone, the test has nothing to race with, so its pass would clear what was seen.
    [Fact]
    public async Task A_final_failure_is_not_retried()
    {
        using var ground = Ground("""{"tests":[{"id":"racy","outcome":"flaky","final":true}]}""");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal(["fail"], output.Events.Select(e => e.GetProperty("event").GetString()));
        Assert.Equal(["racy"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task A_final_failure_of_no_test_that_a_retry_shows_fails_the_run()
    {
        using var ground = Ground("""{"tests":[{"id":"wobbly","outcome":"flaky","beside":"race at a.go:5"}]}""");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Contains(output.Messages(), m => m.Contains("race at a.go:5 failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_second_run_puts_the_test_that_failed_first_and_the_new_test_before_it()
    {
        using var ground = Ground("""{"tests":[{"id":"a","outcome":"pass"},{"id":"b","outcome":"pass"},{"id":"c","outcome":"fail"}]}""", "  flake-retries 0\n");
        await ground.Run();
        ground.Write("order.txt", "");
        ground.Write("tests.json", """{"tests":[{"id":"a","outcome":"pass"},{"id":"b","outcome":"pass"},{"id":"c","outcome":"fail"},{"id":"d","outcome":"pass"}]}""");

        var output = await ground.Run();

        Assert.Contains("unknown 1, recentfailure 1, rest 2", output.Stderr);
        Assert.Equal(["d", "c", "a b"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task A_driver_s_group_runs_in_one_batch_and_timed_tests_share_one_up_to_the_target()
    {
        using var ground = Ground("""{"tests":[{"id":"a","outcome":"pass","group":"C","seconds":15},{"id":"b","outcome":"pass","seconds":15},{"id":"c","outcome":"pass","group":"C","seconds":15}]}""");

        await ground.Run();
        // A first run knows no test's time, so each unit is a batch of its own; a group is one unit.
        Assert.Equal(["a c", "b"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        ground.Write("order.txt", "");

        await ground.Run();
        // Timed now (15 s each): the class is 30 s, past the 20 s target, so b does not join it.
        Assert.Equal(["a c", "b"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        ground.Write("order.txt", "");

        await ground.Run("--batch-target", "1m");
        Assert.Equal(["a c b"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task With_fail_fast_the_batches_after_the_first_failure_do_not_run()
    {
        using var ground = Ground("""{"tests":[{"id":"a","outcome":"pass"},{"id":"b","outcome":"fail"}]}""", "  flake-retries 0\n");
        await ground.Run();
        ground.Write("order.txt", "");
        ground.Write("tests.json", """{"tests":[{"id":"a","outcome":"pass"},{"id":"b","outcome":"fail"},{"id":"new","outcome":"fail"}]}""");

        var output = await ground.Run("--fail-fast");

        Assert.Equal("fail", output.Result);
        Assert.Equal(["new"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("not run after the first failure", output.Stderr + output.Stdout + string.Join('\n', output.Messages()));
    }

    [Fact]
    public async Task A_selection_runs_only_the_tests_it_names()
    {
        using var ground = Ground("""{"tests":[{"id":"pkg.TestA","outcome":"pass"},{"id":"pkg.TestB","outcome":"fail"}]}""");

        var output = await ground.Run("--select", "TestA");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["pkg.TestA"], ground.Read("order.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private const string Filed = """{"tests":[{"id":"A.adds","file":"pay/a.x","outcome":"pass"},{"id":"B.takes","file":"pay/b.x","outcome":"pass"},{"id":"C.runs","file":"payroll/c.x","outcome":"pass"}],"capabilities":[CAPS]}""";

    [Theory]
    [InlineData("pay/b.x", "B.takes")]
    [InlineData("pay", "A.adds B.takes")]
    [InlineData("payroll/", "C.runs")]
    public async Task A_path_selects_the_tests_of_its_file_or_folder(string path, string expected)
    {
        using var ground = Ground(Filed.Replace("CAPS", ""));
        foreach (var file in new[] { "pay/a.x", "pay/b.x", "payroll/c.x" }) ground.Write(file, "");

        var output = await ground.Run("--select", path);

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(expected.Split(' '), ground.Read("order.txt").Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
    }

    // The ground's host has no Postgres, so the run ends missing exactly when it gets as far as asking for one.
    [Theory]
    [InlineData("TestHere", "pass")]
    [InlineData("A.adds", "missing")]
    public async Task A_driver_lists_before_the_services_its_tier_needs_and_they_are_asked_for_only_by_a_selected_test(string item, string result)
    {
        using var ground = Ground(Filed.Replace("CAPS", ""));
        ground.Write(TestPlan.FileName, "setup-budget \"30s\"\npostgres \"18\" {\n  migrate \"true\"\n  schema \"db\"\n  app-role \"app\"\n}\n"
            + RunnerGround.Tier("first", "  select \"{select}\"\n") + "tier \"unit\" {\n  driver-command \"python3\" \"driver.py\"\n  needs \"postgres\"\n}\n");
        ground.Cases("first", "TestHere passed 0.01");

        var output = await ground.Run("--select", item);

        Assert.True(output.Result == result, output.ToString());
        Assert.Equal(result == "pass", output.Stderr.Contains("unit  not run  no selected test is in it", StringComparison.Ordinal));
        Assert.Equal(result == "pass", ground.Exists("argv-first.txt"));
        Assert.False(ground.Exists("order.txt"));
    }

    // A driver whose batches each get a process of their own is not asked twice; one that runs in the process that listed is.
    [Theory]
    [InlineData("", 2)]
    [InlineData("\"parallel\"", 1)]
    public async Task A_tier_listed_before_its_server_runs_its_selected_tests_with_it(string capabilities, int listings)
    {
        using var ground = WarmServerTests.Ground("ok", "tier \"unit\" {\n  driver-command \"python3\" \"driver.py\"\n  needs \"serve\"\n}\n");
        ground.Write("driver.py", Driver);
        ground.Write("tests.json", Filed.Replace("CAPS", capabilities));

        var output = await ground.Run(TimeProvider.System, "--select", "B.takes");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal("B.takes", ground.Read("order.txt").Trim());
        Assert.Equal(listings, ground.Read("listed.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("serve  stopped", output.Stderr);
    }

    [Fact]
    public async Task A_driver_that_breaks_the_protocol_is_unreadable_never_the_change_s()
    {
        using var ground = RunnerGround.Create("tier \"unit\" {\n  driver-command \"sh\" \"-c\" \"echo not-json\"\n}\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Unreadable, output.Exit);
        Assert.Contains("driver faulted", output.Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_test_the_driver_never_reports_fails_rather_than_passing_unseen()
    {
        using var ground = Ground("""{"tests":[{"id":"good","outcome":"pass"},{"id":"lost","outcome":"silent"}]}""", "  flake-retries 0\n");

        var output = await ground.Run();

        Assert.Equal("fail", output.Result);
        Assert.Equal("driver fake never reported this test", Assert.Single(output.Events).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Events_none_keeps_stdout_to_the_result_alone()
    {
        using var ground = Ground("""{"tests":[{"id":"bad","outcome":"fail"}]}""", "  flake-retries 0\n");

        var output = await ground.Run("--events", "none");

        Assert.Single(output.Stdout.TrimEnd().Split('\n'));
        Assert.Contains("FAIL unit bad", output.Stderr);
    }

    [Fact]
    public async Task A_notify_command_gets_each_event_as_json()
    {
        using var ground = Ground("""{"tests":[{"id":"bad","outcome":"fail"}]}""", "  flake-retries 0\n");

        await ground.Run("--notify-command", "cat >> notified.jsonl");

        var e = JsonDocument.Parse(ground.Read("notified.jsonl").Trim()).RootElement;
        Assert.Equal("bad", e.GetProperty("test").GetString());
    }

    // The clock starts at 100 s; the build takes 7 s, and telling a failure or a flake 5 s, after it was noted.
    private static async Task<RunnerOutput> Timed(RunnerGround ground, params string[] args)
    {
        ground.Write("clock", "100");
        return await ground.Run(new FileClock(Path.Combine(ground.Repo, "clock")), ["--notify-command", "n=$(cat clock); echo $((n + 5)) > clock", .. args]);
    }

    private static RunnerGround TimedGround(string tests, string tierBody = "", string build = "echo 107 > clock")
    {
        var ground = Ground(tests);
        ground.Write(TestPlan.FileName, $"build \"sh\" \"-c\" \"{build}\"\n{RunnerGround.Tier("first")}tier \"unit\" {{\n  driver-command \"python3\" \"driver.py\"\n{tierBody}}}\n");
        ground.Cases("first", "opens passed 1");
        return ground;
    }

    // The same figures in the result line, the summary and the record, for the run and for tier `unit`; none for the green tier before it.
    private static void AssertTold(RunnerGround ground, RunnerOutput output, double? first, double? last)
    {
        var tests = output.Json.GetProperty("tests");
        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement;
        var record = summary.GetProperty("record");
        foreach (var run in new[] { tests, summary, record }) Assert.Equal((first, last), Told(run));
        foreach (var tier in new[] { tests.GetProperty("tiers").GetProperty("unit"), summary.GetProperty("tiers")[1], record.GetProperty("tiers")[1] })
            Assert.Equal((first, last), Told(tier));
        foreach (var tier in new[] { tests.GetProperty("tiers").GetProperty("first"), summary.GetProperty("tiers")[0], record.GetProperty("tiers")[0] })
            Assert.Equal((null, null), Told(tier));
    }

    private static (double?, double?) Told(JsonElement holder)
    {
        return (Seconds("firstFailureSeconds"), Seconds("lastFailureSeconds"));

        double? Seconds(string name) => holder.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
    }

    [Fact]
    public async Task A_red_run_says_when_its_first_and_last_failure_were_told_from_the_start_with_its_build()
    {
        using var ground = TimedGround("""{"tests":[{"id":"a","outcome":"fail"},{"id":"good","outcome":"pass"},{"id":"b","outcome":"fail"},{"id":"c","outcome":"fail"}]}""");

        var output = await Timed(ground);

        Assert.Equal("fail", output.Result);
        // Each was told once, the first time it failed: not again by its retry.
        AssertTold(ground, output, 7, 17);
    }

    [Fact]
    public async Task A_flake_is_no_failure_told()
    {
        using var ground = TimedGround("""{"tests":[{"id":"wobbly","outcome":"flaky"},{"id":"good","outcome":"pass"}]}""");

        var output = await Timed(ground);

        Assert.Equal("pass", output.Result);
        Assert.Equal(["fail", "flake"], output.Events.Select(e => e.GetProperty("event").GetString()));
        AssertTold(ground, output, null, null);
    }

    [Fact]
    public async Task A_flake_beside_a_failure_does_not_count_as_the_first()
    {
        using var ground = TimedGround("""{"tests":[{"id":"airy","outcome":"flaky"},{"id":"bad","outcome":"fail"}]}""");

        var output = await Timed(ground);

        Assert.Equal("fail", output.Result);
        // The retry runs before the next batch, so the failure and the flake of `airy` are both told before `bad` fails.
        Assert.Equal(["fail airy", "flake airy", "fail bad"], output.Events.Select(e => $"{e.GetProperty("event").GetString()} {e.GetProperty("test").GetString()}"));
        AssertTold(ground, output, 17, 17);
    }

    [Fact]
    public async Task A_green_run_has_no_failure_times()
    {
        using var ground = TimedGround("""{"tests":[{"id":"good","outcome":"pass"}]}""");

        var output = await Timed(ground);

        Assert.True(output.Exit == 0, output.ToString());
        AssertTold(ground, output, null, null);
    }

    [Fact]
    public async Task With_fail_fast_the_first_failure_told_is_the_last()
    {
        using var ground = TimedGround("""{"tests":[{"id":"a","outcome":"fail"},{"id":"b","outcome":"fail"}]}""", "  flake-retries 0\n");

        var output = await Timed(ground, "--fail-fast");

        Assert.Equal("fail", output.Result);
        AssertTold(ground, output, 7, 7);
    }

    [Fact]
    public async Task A_build_that_fails_is_told_when_it_ends()
    {
        using var ground = TimedGround("""{"tests":[]}""", build: "echo 109 > clock; exit 1");

        var output = await Timed(ground);

        Assert.Equal("fail", output.Result);
        Assert.Equal((9, 9), Told(output.Json.GetProperty("tests")));
    }

    [Fact]
    public async Task A_tier_red_with_no_failing_test_is_told_with_its_verdict()
    {
        using var ground = TimedGround("""{"tests":[{"id":"good","outcome":"pass"}]}""", "  build \"sh\" \"-c\" \"echo 111 > clock; exit 1\"\n");

        var output = await Timed(ground);

        Assert.Equal("fail", output.Result);
        AssertTold(ground, output, 11, 11);
    }
}
