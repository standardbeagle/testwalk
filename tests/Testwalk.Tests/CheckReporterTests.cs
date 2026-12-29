using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>A BeagleTerm command line in a ground's HOME that keeps every record it is given, a line each, and answers with an id.</summary>
internal sealed class FakeBeagleTerm
{
    private readonly string _directory;

    private FakeBeagleTerm(string directory) => _directory = directory;

    /// <param name="before">Shell run once the record is read as <c>$record</c>, before it is kept: what makes this one refuse or hang.</param>
    public static FakeBeagleTerm In(RunnerGround ground, string before = "")
    {
        var fake = new FakeBeagleTerm(Path.Combine(ground.Home, ".beagle-term"));
        Directory.CreateDirectory(fake._directory);
        var bctl = Path.Combine(fake._directory, "bctl");
        File.WriteAllText(bctl, $$"""
            #!/bin/sh
            dir="${0%/*}"
            IFS= read -r record || :
            {{before}}
            [ "$2" = list ] && { echo '{"runs":[]}'; exit 0; }
            printf '{"id":"chk-%s","args":"%s","got":%s}\n' "$$" "$*" "$record" >> "$dir/records"
            echo "{\"id\":\"chk-$$\"}"
            """);
        if (OperatingSystem.IsWindows()) File.WriteAllText(bctl + ".cmd", "@sh \"%~dp0/bctl\" %*\r\n");
        else File.SetUnixFileMode(bctl, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ground.Checks = true;
        return fake;
    }

    public void Write(string name, string text) => File.WriteAllText(Path.Combine(_directory, name), text);

    private JsonElement[] Calls => File.Exists(Path.Combine(_directory, "records"))
        ? [.. File.ReadAllLines(Path.Combine(_directory, "records")).Select(l => JsonDocument.Parse(l).RootElement)]
        : [];

    public JsonElement[] Records => [.. Calls.Select(c => c.GetProperty("got"))];

    public string[] Ids => [.. Calls.Select(c => c.GetProperty("id").GetString()!)];

    public string[] Args => [.. Calls.Select(c => c.GetProperty("args").GetString()!)];

    /// <summary>Each record as <c>tool state</c>, in the order BeagleTerm was told.</summary>
    public string[] Told => [.. Records.Select(r => $"{(r.TryGetProperty("tool", out var t) ? t.GetString() : r.GetProperty("id").GetString())} {r.GetProperty("state").GetString()}")];

    public JsonElement End(string tool) => Records.Single(r => r.GetProperty("tool").GetString() == tool && r.GetProperty("state").GetString() != "running");
}

/// <summary>A run told to BeagleTerm as checks: what it is told, and that the run is the same whatever comes of telling it.</summary>
public sealed class CheckReporterTests
{
    private static string[] Messages(JsonElement end) => [.. end.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("message").GetString()!)];

    [Fact]
    public async Task EachTierIsACheckBegunAsItStartsAndEndedByItsIdWithItsCounts()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  select \"-x\" \"{select}\"\n") + RunnerGround.Tier("api"));
        ground.Cases("unit", "a passed 0.1", "b skipped 0");
        ground.Cases("api", "c passed 0.1");
        var beagleterm = FakeBeagleTerm.In(ground);

        var run = await ground.Run();

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal(["testwalk unit running", "testwalk unit passed", "testwalk api running", "testwalk api passed"], beagleterm.Told);
        Assert.All(beagleterm.Args, a => Assert.Equal("check report --format beagle-json --file -", a));
        var begun = beagleterm.Records[0];
        Assert.Equal("test", begun.GetProperty("kind").GetString());
        Assert.Equal(ground.Repo, begun.GetProperty("cwd").GetString());
        Assert.Equal("testwalk --tier unit", begun.GetProperty("command").GetString());
        var end = beagleterm.End("testwalk unit");
        Assert.Equal(beagleterm.Ids[0], end.GetProperty("id").GetString());
        Assert.Equal((1, 0, 1, 0), (end.GetProperty("passed").GetInt32(), end.GetProperty("failed").GetInt32(), end.GetProperty("skipped").GetInt32(), end.GetProperty("exitCode").GetInt32()));
    }

    [Fact]
    public async Task AFailedTestIsNamedAndPlacedAtItsFileAndLine()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Write("src/helper.ts", "");
        ground.Write("src/sum.test.ts", "");
        ground.Write("then-unit.sh", """
            cat > "$reports/results.xml" <<'XML'
            <testsuites><testsuite name="s">
            <testcase name="adds" file="src/sum.test.ts"><failure message="expected 3 to be 4">Error: expected 3 to be 4
             ❯ node_modules/vitest/x.js:1:1
             ❯ src/helper.ts:3:7
             ❯ src/sum.test.ts:12:5</failure></testcase>
            <testcase name="lost"><failure message="no"/></testcase>
            </testsuite></testsuites>
            XML
            exit 1
            """);
        var beagleterm = FakeBeagleTerm.In(ground);

        var run = await ground.Run();

        Assert.Equal(1, run.Exit);
        var end = beagleterm.End("testwalk unit");
        Assert.Equal(("failed", 2, 0, 1), (end.GetProperty("state").GetString(), end.GetProperty("failed").GetInt32(), end.GetProperty("errors").GetInt32(), end.GetProperty("exitCode").GetInt32()));
        var tests = end.GetProperty("failedTests").EnumerateArray().ToArray();
        Assert.Equal(["adds", "lost"], tests.Select(t => t.GetProperty("name").GetString()));
        Assert.Equal((Path.GetFullPath("src/sum.test.ts", ground.Repo), 12), (tests[0].GetProperty("file").GetString(), tests[0].GetProperty("line").GetInt32()));
        Assert.False(tests[1].TryGetProperty("file", out _));
        var placed = Assert.Single(end.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal(("adds: expected 3 to be 4", 12, 5), (placed.GetProperty("message").GetString(), placed.GetProperty("line").GetInt32(), placed.GetProperty("col").GetInt32()));
    }

    [Fact]
    public async Task ABrokenBuildIsACheckWithTheCompilersErrorsAndNoTierIsShown()
    {
        using var ground = RunnerGround.Create("build \"sh\" \"build.sh\"\n" + RunnerGround.Tier("unit"));
        ground.Write("src/A.cs", "");
        ground.Write("build.sh", """
            here=$(pwd -W 2>/dev/null || pwd)   # as Windows writes it, where Git's sh has a way of its own
            echo "$here/src/A.cs(3,9): warning CS0168: unused [$here/a.csproj]"
            echo "$here/src/A.cs(12,5): error CS1002: ; expected [$here/a.csproj]"
            echo "$here/src/A.cs(12,5): error CS1002: ; expected [$here/a.csproj]"
            exit 1
            """);
        var beagleterm = FakeBeagleTerm.In(ground);

        await ground.Run();

        Assert.Equal(["testwalk build running", "testwalk build failed"], beagleterm.Told);
        var end = beagleterm.End("testwalk build");
        Assert.Equal(("build", 1, 1), (end.GetProperty("kind").GetString(), end.GetProperty("errors").GetInt32(), end.GetProperty("warnings").GetInt32()));
        var error = end.GetProperty("diagnostics")[0];
        Assert.Equal(("; expected", "CS1002", Path.GetFullPath("src/A.cs", ground.Repo), 12),
            (error.GetProperty("message").GetString(), error.GetProperty("code").GetString(), error.GetProperty("file").GetString(), error.GetProperty("line").GetInt32()));
    }

    [Fact]
    public async Task WhatOnlyTheRunFindsFailsItsLastTier()
    {
        using var ground = RunnerGround.Create("budget \"1s\"\ntolerance 1\n" + RunnerGround.Tier("unit") + RunnerGround.Tier("api"));
        ground.Cases("unit", "a passed 0.1");
        ground.Cases("api", "c passed 0.1");
        var beagleterm = FakeBeagleTerm.In(ground);

        var run = await ground.Run(new ScriptedClock(TimeSpan.Zero, TimeSpan.FromSeconds(10)));

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Equal("passed", beagleterm.End("testwalk unit").GetProperty("state").GetString());
        var last = beagleterm.End("testwalk api");
        Assert.Equal("failed", last.GetProperty("state").GetString());
        Assert.StartsWith("budget: ", Assert.Single(Messages(last)));
    }

    [Fact]
    public async Task ASelectionNoTierRanIsNotShownAsAPass()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  select \"-x\" \"{select}\"\n"));
        var beagleterm = FakeBeagleTerm.In(ground);

        var run = await ground.Run("--select", "gone");

        Assert.Equal(CheckExitCodes.Vacuous, run.Exit);
        var end = beagleterm.End("testwalk unit");
        Assert.Equal(("failed", CheckExitCodes.Vacuous), (end.GetProperty("state").GetString(), end.GetProperty("exitCode").GetInt32()));
        Assert.Equal("testwalk --tier unit --select gone", end.GetProperty("command").GetString());
    }

    [Theory]
    [InlineData("echo no daemon >&2; exit 1", 0)]
    [InlineData("echo not json; exit 0", 0)]
    public async Task ARunThatCannotTellBeagleTermIsTheSameRun(string before, int told)
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit") + RunnerGround.Tier("api"));
        ground.Cases("unit", "a passed 0.1");
        ground.Cases("api", "c passed 0.1");
        var silent = await ground.Run();
        var beagleterm = FakeBeagleTerm.In(ground, $"echo x >> \"$dir/calls\"; {before}");

        var run = await ground.Run();

        Assert.Equal(told, beagleterm.Records.Length);
        // Off after the first: a host with no daemon is asked once a run.
        Assert.Single(File.ReadAllLines(Path.Combine(ground.Home, ".beagle-term", "calls")));
        Assert.Equal((silent.Exit, silent.Stdout, WithoutRun(silent.Stderr)), (run.Exit, run.Stdout, WithoutRun(run.Stderr)));
        Assert.Empty(Directory.GetFiles(ground.Ledgers));

        static string WithoutRun(string text) => System.Text.RegularExpressions.Regex.Replace(text, "run [0-9a-z]{26}", "run");
    }

    [Fact]
    public async Task ACheckBeagleTermForgotIsToldAgainAsItsOwn()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.1");
        var beagleterm = FakeBeagleTerm.In(ground, Forgets);

        await ground.Run();

        Assert.Equal(["testwalk unit running", "testwalk unit passed"], beagleterm.Told);
    }

    [Fact]
    public async Task ARunInsideAnotherReportsNothing()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        FakeBeagleTerm.In(ground);
        string? Outer(string name) => name switch { "HOME" => ground.Home, RunLedger.RunVariable => "outer", _ => null };
        await using var reporter = Notify.CheckReporter.For(Outer, ground.Repo, TextWriter.Null);
        reporter.Begin(new Notify.CheckStart("test", "testwalk unit", "testwalk"));
        await reporter.DisposeAsync();
        Assert.False(File.Exists(Path.Combine(ground.Home, ".beagle-term", "records")));
    }

    [UnixFact]
    public async Task AStoppedRunEndsItsCheckAsCancelled()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.HoldTier("unit");
        var beagleterm = FakeBeagleTerm.In(ground);
        using var stop = new CancellationTokenSource();
        var run = ground.RunUntil(stop.Token);
        var held = await ground.UntilHeld("unit", run);

        stop.Cancel();
        await held.Run;

        Assert.Equal(["testwalk unit running", "testwalk unit cancelled"], beagleterm.Told);
    }

    [Fact]
    public async Task AReapEndsTheChecksAKilledRunLeftOpen()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var beagleterm = FakeBeagleTerm.In(ground);
        Directory.CreateDirectory(ground.Ledgers);
        // A runner that cannot be alive: this process's pid, started at another time.
        File.WriteAllText(Path.Combine(ground.Ledgers, "dead.json"),
            $$"""{"run":"dead","runner":{"pid":{{System.Environment.ProcessId}},"startTime":1},"repo":"/r","resources":[],"checks":["chk-9"]}""");

        await ground.Run("reap");

        Assert.Equal(["chk-9 cancelled"], beagleterm.Told);
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    private const string Dead = """{"run":"dead","runner":{"pid":1,"startTime":0},"repo":"/r","resources":[{"kind":"directory","path":"/nonexistent/testwalk"}],"checks":["chk-9"]}""";

    [Fact]
    public async Task AReapThatCannotTellBeagleTermLeavesTheChecksToTheNext()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        FakeBeagleTerm.In(ground, "echo no daemon >&2; exit 1");
        Directory.CreateDirectory(ground.Ledgers);
        var ledger = Path.Combine(ground.Ledgers, "dead.json");
        File.WriteAllText(ledger, Dead);

        var first = await ground.Run("reap");
        Assert.Contains("reaped run dead", first.Stderr);
        Assert.Contains("chk-9", await File.ReadAllTextAsync(ledger));
        Assert.DoesNotContain("nonexistent", await File.ReadAllTextAsync(ledger));
        // The run is reaped once: what is left is BeagleTerm's, and nothing is printed about it.
        var second = await ground.Run("reap");
        Assert.Equal((0, ""), (second.Exit, second.Stderr));

        var beagleterm = FakeBeagleTerm.In(ground);
        await ground.Run("reap");
        Assert.Equal(["chk-9 cancelled"], beagleterm.Told);
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    [Fact]
    public async Task AReapDropsACheckBeagleTermNoLongerKnows()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var beagleterm = FakeBeagleTerm.In(ground, Forgets);
        Directory.CreateDirectory(ground.Ledgers);
        File.WriteAllText(Path.Combine(ground.Ledgers, "dead.json"), Dead);

        await ground.Run("reap");

        Assert.Empty(beagleterm.Told);
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    [Fact]
    public async Task ARunThatCannotEndItsCheckLeavesItsLedgerNamingOnlyThat()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.1");
        var beagleterm = FakeBeagleTerm.In(ground, "[ -f \"$dir/records\" ] && { echo no daemon >&2; exit 1; }");

        var run = await ground.Run();

        Assert.True(run.Exit == 0, run.ToString());
        var left = JsonDocument.Parse(await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(ground.Ledgers)))).RootElement;
        Assert.Equal(beagleterm.Ids, left.GetProperty("checks").EnumerateArray().Select(c => c.GetString()));
        Assert.Empty(left.GetProperty("resources").EnumerateArray());
    }

    // Knows no id it is given, as a BeagleTerm that restarted does.
    private const string Forgets = "case \"$record\" in *'\"id\"'*) echo not-found >&2; exit 1;; esac";

    // Answers nothing, having said so in hung-<n>.
    private const string Hang = "echo x > \"$dir/hung-$$\"; exec sleep 300";

    private static readonly Notify.CheckEnd Passed = new(true, 0, 1, 0, 0, [], []);

    private static Notify.CheckReporter Reporter(RunnerGround ground, TimeProvider time) =>
        Notify.CheckReporter.For(name => name == "HOME" ? ground.Home : null, ground.Repo, TextWriter.Null, time);

    /// <summary>Waits until <paramref name="count"/> calls hang, then lets the last one's time run out.</summary>
    private static async Task TimeOut(RunnerGround ground, FakeTimeProvider time, int count)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (Directory.GetFiles(Path.Combine(ground.Home, ".beagle-term"), "hung-*").Length < count) await Task.Delay(5, deadline.Token);
        time.Advance(Notify.CheckReporter.CallTimeout);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnEndNotAnsweredInTimeIsToldAgainAndTheChecksAfterItAreTold()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var beagleterm = FakeBeagleTerm.In(ground, $"case \"$record\" in *passed*) [ -f \"$dir/slow\" ] || {{ echo x > \"$dir/slow\"; {Hang}; }};; esac");
        var time = new FakeTimeProvider();
        var closed = new List<string>();
        await using (var reporter = Reporter(ground, time))
        {
            reporter.End(reporter.Begin(new Notify.CheckStart("test", "unit", "testwalk")), Passed, closed.Add);
            await TimeOut(ground, time, 1);
            reporter.End(reporter.Begin(new Notify.CheckStart("test", "api", "testwalk")), Passed, closed.Add);
        }

        Assert.Equal(["unit running", "unit passed", "api running", "api passed"], beagleterm.Told);
        Assert.Equal([beagleterm.Ids[0], beagleterm.Ids[2]], closed);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnEndKeptButNotAnsweredInTimeIsNotASecondCheck()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var beagleterm = FakeBeagleTerm.In(ground, $$"""
            case "$record" in *passed*)
              [ -f "$dir/slow" ] && { echo not-found >&2; exit 1; }
              echo x > "$dir/slow"
              printf '{"id":"chk-%s","args":"","got":%s}\n' "$$" "$record" >> "$dir/records"
              {{Hang}};;
            esac
            """);
        var time = new FakeTimeProvider();
        var closed = new List<string>();
        await using (var reporter = Reporter(ground, time))
        {
            reporter.End(reporter.Begin(new Notify.CheckStart("test", "unit", "testwalk")), Passed, closed.Add);
            await TimeOut(ground, time, 1);
        }

        Assert.Equal(["unit running", "unit passed"], beagleterm.Told);
        Assert.Equal([beagleterm.Ids[0]], closed);
    }

    [Fact(Timeout = 60_000)]
    public async Task ABeagleTermThatStopsAnsweringIsLeftAloneAfterTheSecondCall()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var beagleterm = FakeBeagleTerm.In(ground, $"[ -f \"$dir/records\" ] && {{ {Hang}; }}");
        var time = new FakeTimeProvider();
        var closed = new List<string>();
        await using (var reporter = Reporter(ground, time))
        {
            reporter.End(reporter.Begin(new Notify.CheckStart("test", "unit", "testwalk")), Passed, closed.Add);
            reporter.End(reporter.Begin(new Notify.CheckStart("test", "api", "testwalk")), Passed, closed.Add);
            await TimeOut(ground, time, 1);
            await TimeOut(ground, time, 2);
        }

        Assert.Equal(["unit running"], beagleterm.Told);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(ground.Home, ".beagle-term"), "hung-*").Length);
        Assert.Empty(closed);
    }

    [Fact]
    public async Task ABuildThatPassedHasWarningsAndNoErrors()
    {
        using var ground = RunnerGround.Create("build \"sh\" \"build.sh\"\n" + RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.1");
        ground.Write("gen.go", "");
        ground.Write("a.c", "");
        ground.Write("build.sh", "echo 'gen.go:1: wrote 3 types'\necho 'a.c:3:1: warning: unused'\n");
        var beagleterm = FakeBeagleTerm.In(ground);

        await ground.Run();

        var end = beagleterm.End("testwalk build");
        Assert.Equal(("passed", 0, 1), (end.GetProperty("state").GetString(), end.GetProperty("errors").GetInt32(), end.GetProperty("warnings").GetInt32()));
        Assert.Equal(["unused"], Messages(end));
    }

    [Fact]
    public async Task TheLedgerNamesACheckOnlyWhileItIsOpen()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var ledger = RunLedger.Open(ground.Ledgers, "r", ground.Repo);
        var file = Path.Combine(ground.Ledgers, "r.json");
        ledger.CheckOpened("chk-1");
        Assert.Contains("chk-1", await File.ReadAllTextAsync(file));
        ledger.CheckClosed("chk-1");
        Assert.DoesNotContain("checks", await File.ReadAllTextAsync(file));
        ledger.CheckOpened("chk-2");
        ledger.Delete();
        // Torn down, but BeagleTerm still shows the check: it is named until that ends.
        Assert.Contains("chk-2", await File.ReadAllTextAsync(file));
        ledger.CheckClosed("chk-2");
        Assert.False(File.Exists(file));
    }
}

/// <summary>Where a failure is, read from the text each runner prints.</summary>
public sealed class SourceLocationsTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("testwalk-places-").FullName;

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private string Touch(string relative)
    {
        var path = Path.GetFullPath(relative, _repo);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    [Theory]
    [InlineData("   at Ns.T.M() in {repo}/a dir/T.cs:line 42", "a dir/T.cs", 42, null)]
    [InlineData("   at Ns.T.M() in /_/tests/T.cs:line 7", "tests/T.cs", 7, null)]
    [InlineData("    at Object.<anonymous> ({repo}/web/a.spec.ts:12:5)", "web/a.spec.ts", 12, 5)]
    [InlineData("    at file://{repo}/web/a.mjs:3:9", "web/a.mjs", 3, 9)]
    [InlineData("tests/test_x.py:9: AssertionError", "tests/test_x.py", 9, null)]
    [InlineData("panicked at src/lib.rs:10:3:", "src/lib.rs", 10, 3)]
    [InlineData("at /usr/lib/gone.js:1:1\n    at {repo}/node_modules/v/i.js:2:2\n    at {repo}/web/b.ts:4:1", "web/b.ts", 4, 1)]
    public void AFrameInTheRepositoryIsThePlace(string trace, string file, int line, int? column)
    {
        var path = Touch(file);
        Touch("node_modules/v/i.js");
        var test = new TestCaseResult("t", "t", TestOutcome.Failed, null, "r.xml") { Trace = trace.Replace("{repo}", _repo, StringComparison.Ordinal) };
        Assert.Equal(new SourceLocation(path, line, column), new SourceLocations(_repo).Of(test));
    }

    [Fact]
    public void APathIsReadFromBesideTheTestAndAPlaceTheReportGivesIsKept()
    {
        var go = Touch("calc/calc_test.go");
        var places = new SourceLocations(_repo);
        var test = new TestCaseResult("t", "t", TestOutcome.Failed, null, "r.xml") { SourceFile = "calc/calc_test.go" };
        Assert.Equal(new SourceLocation(go, 12), places.Of(test with { Message = "calc_test.go:12: got 1, want 0" }));
        Assert.Equal(new SourceLocation(go, 5), places.Of(test with { SourceLine = 5 }));
        Assert.Equal(new SourceLocation(go, null), places.Of(test));
        Assert.Null(places.Of(test with { SourceFile = "../outside.go", Trace = "/etc/passwd:1" }));
    }

    [Fact]
    public void CompilersErrorsComeFirstEachOnce()
    {
        var c = Touch("src/a.c");
        var go = Touch("b.go");
        var lines = new SourceLocations(_repo).Compiler("""
            src/a.c:3:1: warning: unused variable 'x'
            src/a.c:4:2: error: expected ';'
            src/a.c:4:2: error: expected ';'
            ./b.go:7:3: undefined: foo
            src/a.c:9: some log line
            gone.ts(1,2): error TS2322: Type 'a'
            """, 10).ToArray();
        Assert.Equal(
        [
            new CompilerLine(new SourceLocation(c, 4, 2), true, null, "expected ';'"),
            new CompilerLine(new SourceLocation(go, 7, 3), true, null, "undefined: foo"),
            new CompilerLine(null, true, "TS2322", "gone.ts: Type 'a'"),
            new CompilerLine(new SourceLocation(c, 3, 1), false, null, "unused variable 'x'"),
        ], lines);
    }
}
