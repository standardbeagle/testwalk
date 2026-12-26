using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Testwalk.Config;
using Testwalk.Notify;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>What a run would tell its terminal, all of it: the real one writes only what stands at each tick.</summary>
internal sealed class ToldStatus() : ProgramStatus(null, "", timed: false)
{
    private readonly List<(string Text, int? Progress)> _told = [];

    public override void Working(string message, int? progress = null)
    {
        lock (_told) _told.Add((message, progress));
    }

    /// <summary>The counts told of <paramref name="tier"/>, without repetitions, as <c>finished/total</c>.</summary>
    public string[] Counts(string tier)
    {
        lock (_told)
        {
            var counts = _told.Select(t => Regex.Match(t.Text, $"^{tier}: (\\d+) of (\\d+) ")).Where(m => m.Success).Select(m => $"{m.Groups[1]}/{m.Groups[2]}").ToList();
            return [.. counts.Where((c, i) => i == 0 || counts[i - 1] != c)];
        }
    }
}

/// <summary>What is written to the terminal (OSC 7501), and when.</summary>
[Trait("Tier", "Unit")]
public sealed class ProgramStatusTests
{
    public static List<(string State, int? Progress, string Text)> Reports(string output) =>
        [.. Regex.Matches(output, @"\e\]7501;state=(\w+):app=testwalk(?::progress=(\d+))?:msg=([A-Za-z0-9+/=]*)\e\\").Select(m =>
            (m.Groups[1].Value, m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : (int?)null, Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[3].Value))))];

    private static List<(string State, int? Progress, string Text)> Reports(MemoryStream terminal) => Reports(Encoding.ASCII.GetString(terminal.ToArray()));

    [Fact]
    public void Ticks_write_what_was_told_last_and_only_when_it_changed()
    {
        var terminal = new MemoryStream();
        var status = new ProgramStatus(terminal, "starting", timed: false);
        status.Working("unit: 1 of 4 tests", 25);
        status.Working("unit: 2 of 4 tests", 50);
        status.Tick();
        status.Tick();
        status.Working("unit: 3 of 4 tests", 75);
        status.Tick();
        status.Done("1 failed, 3 passed");
        status.Failed("too late");

        Assert.Equal([("working", 50, "unit: 2 of 4 tests"), ("working", 75, "unit: 3 of 4 tests"), ("done", null, "1 failed, 3 passed")], Reports(terminal));
    }

    /// <summary>A terminal that takes its time with a report.</summary>
    private sealed class Slow : MemoryStream
    {
        public readonly ManualResetEventSlim Writing = new(), GoOn = new();

        public int Begun;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Interlocked.Increment(ref Begun);
            Writing.Set();
            GoOn.Wait(TimeSpan.FromSeconds(30));
            base.Write(buffer);
        }
    }

    [Fact]
    public async Task The_end_waits_for_a_report_that_is_being_written()
    {
        var terminal = new Slow();
        var status = new ProgramStatus(terminal, "starting", timed: false);
        var tick = Task.Run(status.Tick);
        Assert.True(terminal.Writing.Wait(TimeSpan.FromSeconds(30)));
        using var ending = new ManualResetEventSlim();
        var end = Task.Run(() =>
        {
            ending.Set();
            status.Done("over");
        });
        Assert.True(ending.Wait(TimeSpan.FromSeconds(30)));
        await Task.Delay(200);
        Assert.False(end.IsCompleted);
        Assert.Equal(1, terminal.Begun);
        terminal.GoOn.Set();
        await Task.WhenAll(tick, end);

        Assert.Equal(["working", "done"], Reports(terminal).Select(r => r.State));
    }

    [Fact]
    public void A_run_that_is_over_at_once_writes_nothing()
    {
        var terminal = new MemoryStream();
        new ProgramStatus(terminal, "starting").Done("400 tests passed");

        Assert.Empty(terminal.ToArray());
    }

    [Fact]
    public void A_text_with_control_characters_or_without_end_makes_a_report_the_terminal_takes()
    {
        var terminal = new MemoryStream();
        new ProgramStatus(terminal, "a\nb\e]c\u009b" + new string('x', 5000), timed: false).Tick();

        var report = Assert.Single(Reports(terminal));
        Assert.DoesNotContain(report.Text, char.IsControl);
        Assert.StartsWith("a b ]c", report.Text);
        Assert.Equal(200, report.Text.Length);
    }

    public static TheoryData<string, CheckResult, bool, string, string> Ends => new()
    {
        { "pass", CheckResult.Pass.Clean with { Tests = Tests(400, 0, 0) }, false, "done", "400 tests passed" },
        { "skipped", CheckResult.Pass.Clean with { Tests = Tests(400, 0, 2) }, false, "done", "400 tests passed, 2 skipped" },
        { "failed tests", Fail("unit") with { Tests = Tests(397, 3, 0) }, false, "done", "3 failed, 397 passed" },
        { "failed otherwise", Fail("build") with { Tests = Tests(0, 0, 0) }, false, "done", "failed, and not on a test" },
        { "vacuous", new CheckResult.Vacuous("no test"), false, "done", "nothing was tested" },
        { "unreadable", new CheckResult.Unreadable("the driver died"), false, "error", "no verdict" },
        { "stopped by its user", new CheckResult.Unreadable("the run was stopped"), true, "idle", "stopped" },
        { "stopped, and something survived", Fail("leak") with { Tests = Tests(4, 0, 0) }, true, "idle", "stopped" },
        { "stopped by tman", new CheckResult.Stopped(124, "timeout"), false, "error", "no verdict: tman stopped it" },
        { "missing", new CheckResult.Missing("no setsid"), false, "error", "a tool or service is missing" },
        { "busy", new CheckResult.HostBusy([], "a busy host"), false, "error", "no verdict: the host was too busy" },
    };

    private static CheckResult Fail(string where) => new CheckResult.Fail([new Finding(where, "broke", "mend it")]);

    private static System.Text.Json.Nodes.JsonObject Tests(int passed, int failed, int skipped) => new() { ["passed"] = passed, ["failed"] = failed, ["skipped"] = skipped };

    [Theory]
    [MemberData(nameof(Ends), DisableDiscoveryEnumeration = true)]
    public void Only_a_run_without_a_verdict_is_an_error(string what, CheckResult result, bool stopped, string state, string text)
    {
        var terminal = new MemoryStream();
        var status = new ProgramStatus(terminal, "starting", timed: false);
        status.Tick();
        status.Ended(result, stopped);

        Assert.True((state, null, text) == Reports(terminal)[^1], $"{what}: {Reports(terminal)[^1]}");
    }
}

/// <summary>The built testwalk in a terminal of its own (util-linux's <c>script</c>).</summary>
[Trait("Tier", "Integration")]
public sealed class ProgramStatusTerminalTests
{
    // `a` passes, then `b` waits for the file `go` and fails. Notes whether it was given the terminal's secret.
    private const string Driver = """
        import json, os, sys, time
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        open("token", "w").write(os.environ.get("OSC7577_TOKEN", "none"))
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"]})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": "a"}, {"id": "b"}]})
            elif op == "run":
                for i in req["ids"]:
                    while i == "b" and not os.path.exists("go"): time.sleep(0.02)
                    send({"id": rid, "op": "event", "test": i, "outcome": "fail" if i == "b" else "pass", "seconds": 0.01, "message": "broke"})
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    private static async Task<(int Exit, string Terminal)> InTerminal(RunnerGround ground, string redirect, string? until = null)
    {
        ground.Write("driver.py", Driver);
        var testwalk = $"dotnet exec --runtimeconfig \"{WorktrackProcess.Stem}.runtimeconfig.json\" --depsfile \"{WorktrackProcess.Stem}.deps.json\" \"{WorktrackProcess.Stem}.dll\"";
        var start = new ProcessStartInfo("script", ["-qec", $"{testwalk} --no-schedule --no-history {redirect}", "/dev/null"])
        {
            WorkingDirectory = ground.Repo, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var name in new[] { TestRun.ReportsVariable, "TMAN_ROOM_FILE", "TMAN_RESTART" }) start.Environment.Remove(name);
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["HOME"] = ground.Home, ["TERM"] = "xterm-256color", ["TESTWALK_TMAN"] = "off", ["TESTWALK_CHECKS"] = "off", ["OSC7577_TOKEN"] = "not-a-real-token-000000",
        }) start.Environment[name] = value;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var script = Process.Start(start)!;
        try
        {
            var stderr = script.StandardError.ReadToEndAsync(limit.Token);
            if (until is null) ground.Write("go", "");
            var stdout = new StringBuilder();
            var some = new char[4096];
            for (int n; (n = await script.StandardOutput.ReadAsync(some, limit.Token)) > 0;)
            {
                stdout.Append(some, 0, n);
                if (until is not null && !ground.Exists("go") && stdout.ToString().Contains(until, StringComparison.Ordinal)) ground.Write("go", "");
            }
            await script.WaitForExitAsync(limit.Token);
            return (script.ExitCode, stdout + await stderr);
        }
        finally
        {
            if (!script.HasExited) script.Kill(entireProcessTree: true);
        }
    }

    private static RunnerGround Ground() => RunnerGround.Create("tier \"unit\" {\n  driver-command \"python3\" \"driver.py\"\n  flake-retries 0\n}\n");

    [Fact]
    public async Task A_run_reports_how_far_it_is_then_its_result_and_keeps_the_terminal_s_secret()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ground = Ground();

        var (exit, terminal) = await InTerminal(ground, "", until: "progress=50");

        Assert.True(exit == 1, terminal);
        var reports = ProgramStatusTests.Reports(terminal);
        Assert.Contains(("working", 50, "unit: 1 of 2 tests"), reports);
        Assert.All(reports.SkipLast(1), r => Assert.Equal("working", r.State));
        Assert.Equal(("done", null, "1 failed, 1 passed"), reports[^1]);
        Assert.Equal("none", ground.Read("token"));
    }

    [Fact]
    public async Task Piped_output_gets_no_report_and_neither_does_the_terminal_behind_it()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var ground = Ground();

        var (exit, terminal) = await InTerminal(ground, "> piped 2>&1");

        Assert.True(exit == 1, terminal + ground.Read("piped"));
        Assert.Contains("\"failed\":1", ground.Read("piped"));
        Assert.DoesNotContain("\e]7501;", ground.Read("piped"));
        Assert.DoesNotContain("\e]7501;", terminal);
    }
}
