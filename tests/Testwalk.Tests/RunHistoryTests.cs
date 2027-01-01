using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Testwalk.Engine;
using Testwalk.Reports;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

/// <summary>The run file itself: appended by several at once, bounded, and read past what does not read.</summary>
[Trait("Tier", "Unit")]
public sealed class RunHistoryTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("testwalk-runs-");

    private string File => Path.Combine(_directory.FullName, "history", "a.runs.jsonl");

    public void Dispose() => _directory.Delete(recursive: true);

    internal static RunRecord Record(int number, string? commit = null, double wall = 1, string result = "ok", bool? dirty = false, string host = "box",
        string mode = RunSelection.Run, int selected = 0, double? first = null, double? last = null) =>
        new(RunHistory.Schema, Start.AddHours(number), $"run-{number:0000}", commit, null, dirty, "0.9.0", null, host, 8, new(mode, null, selected),
            result, wall, [new("unit", result, 10, result == "ok" ? 10 : 9, result == "ok" ? 0 : 1, 0, 0, wall / 2, wall, null, first, last)], [], null, null, first, last);

    [Fact]
    public async Task Runs_that_end_at_once_each_keep_their_line()
    {
        var ct = CancellationToken.None;

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => RunHistory.AppendAsync(File, Record(i), ct), ct)));

        var (runs, unread) = await RunHistory.ReadAsync(File, ct);
        Assert.Equal(0, unread);
        Assert.Equal(Enumerable.Range(0, 40).Select(i => $"run-{i:0000}"), runs.Select(r => r.Run));
        Assert.Equal(40, System.IO.File.ReadAllLines(File).Length);
    }

    [Fact]
    public async Task Past_its_size_the_oldest_lines_go_and_the_newest_stay_whole()
    {
        var ct = CancellationToken.None;
        const int max = 8 * 1024;

        for (var i = 0; i < 100; i++)
        {
            await RunHistory.AppendAsync(File, Record(i), ct, max);
            Assert.True(new FileInfo(File).Length <= max);
        }

        var (runs, unread) = await RunHistory.ReadAsync(File, ct);
        Assert.Equal(0, unread);
        Assert.InRange(runs.Length, 5, 99);
        Assert.Equal(Enumerable.Range(100 - runs.Length, runs.Length).Select(i => $"run-{i:0000}"), runs.Select(r => r.Run));

        // One line larger than the whole file may be is still the newest run's.
        await RunHistory.AppendAsync(File, Record(100), ct, maxBytes: 10);
        Assert.Equal("run-0100", Assert.Single((await RunHistory.ReadAsync(File, ct)).Runs).Run);
    }

    [Fact]
    public async Task A_line_cut_short_swallows_no_other_and_a_run_brought_twice_counts_once()
    {
        var ct = CancellationToken.None;
        await RunHistory.AppendAsync(File, Record(1), ct);
        var line = await System.IO.File.ReadAllTextAsync(File, ct);
        await System.IO.File.AppendAllTextAsync(File, line + line[..40], ct);

        await RunHistory.AppendAsync(File, Record(2), ct);
        await System.IO.File.AppendAllTextAsync(File, "{\"schema\":\"testwalk.run/9\"}\nnull\n", ct);

        var (runs, unread) = await RunHistory.ReadAsync(File, ct);
        Assert.Equal(["run-0001", "run-0002"], runs.Select(r => r.Run));
        Assert.Equal(3, unread);
    }

    [Fact]
    public void A_course_is_one_machines_and_its_median_is_of_the_runs_that_passed()
    {
        var courses = TierCourse.Of([Record(1, wall: 1), Record(2, wall: 9, result: "fail"), Record(3, wall: 3), Record(4, result: "unreadable"), Record(5, wall: 7, host: "other")]);

        var none = new FailureMedians(0, null, null);
        Assert.Equal([new("unit", "box", 8, 4, 1, 1, 2, 1, 10, 0, none), new("unit", "other", 8, 1, 0, 0, 7, 3.5, 10, 0, none)], courses.AsEnumerable());
    }

    [Fact]
    public void Failure_medians_are_of_the_red_runs_that_recorded_them()
    {
        ImmutableArray<RunRecord> runs =
        [
            Record(1), Record(2, result: "fail"), Record(3, result: "fail", first: 4, last: 10), Record(4, result: "fail", first: 6, last: 30),
            Record(5, result: "unreadable", first: 1, last: 1), Record(6, result: "fail", first: 9, last: 9, host: "other"),
        ];

        Assert.Equal([new(2, 5, 20), new(1, 9, 9)], TierCourse.Of(runs).Select(t => t.Failures));
        Assert.Equal([new("box", 8, 5, new(2, 5, 20)), new("other", 8, 1, new(1, 9, 9))], RunCourse.Of(runs).AsEnumerable());
    }

    [Fact]
    public async Task A_line_written_before_the_failure_times_still_reads()
    {
        var ct = CancellationToken.None;
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        await System.IO.File.WriteAllTextAsync(File, """
            {"schema":"testwalk.run/1","time":"2026-12-01T00:00:00+00:00","run":"old","commit":null,"base":null,"dirty":null,"testwalk":"0.8.0","statewalk":null,"host":"box","cores":8,"selection":{"mode":"run","tiers":null,"selected":0},"result":"fail","wallSeconds":3,"tiers":[{"name":"unit","result":"fail","tests":2,"passed":1,"failed":1,"skipped":0,"flaky":0,"seconds":1,"wallSeconds":3,"leftOut":null}],"notRun":[],"models":null,"peakMemoryMb":null}

            """, ct);
        await RunHistory.AppendAsync(File, Record(1, result: "fail", first: 4, last: 10), ct);

        var (runs, unread) = await RunHistory.ReadAsync(File, ct);

        Assert.Equal((2, 0), (runs.Length, unread));
        Assert.Equal(((double?)null, (double?)null), (runs[0].FirstFailureSeconds, runs[0].Tiers[0].LastFailureSeconds));
        var course = Assert.Single(TierCourse.Of(runs));
        Assert.Equal((2, new FailureMedians(1, 4, 10)), (course.Failed, course.Failures));
    }
}

/// <summary>What a run leaves in the run file and the summary, and what <c>testwalk stats</c> says of it.</summary>
[Trait("Tier", "Integration")]
public sealed class RunRecordTests
{
    private static readonly string Plan = RunnerGround.Tier("unit") + RunnerGround.Tier("slow", "  named-only\n") + RunnerGround.Tier("web");

    private static RunnerGround Ground(string? plan = null)
    {
        var ground = RunnerGround.Create(plan ?? Plan);
        ground.Write(".gitignore", "argv-*\nenv-*\npid-*\nreports-*\nledger-*.json\nflaky-*\n");
        ground.Cases("unit", "adds passed 0.5", "breaks passed 0.25", "later skipped 0");
        ground.Cases("web", "opens passed 1");
        ground.CommitAll("runs");
        return ground;
    }

    private static string? RunFile(RunnerGround ground) =>
        Directory.Exists(TestHistory.DirectoryUnder(ground.Home)) ? Directory.GetFiles(TestHistory.DirectoryUnder(ground.Home), "*.runs.jsonl").SingleOrDefault() : null;

    private static JsonElement[] Lines(RunnerGround ground) =>
        RunFile(ground) is { } file ? [.. File.ReadAllLines(file).Select(l => JsonDocument.Parse(l).RootElement)] : [];

    private static JsonElement InSummary(RunnerGround ground) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement.GetProperty("record");

    private static string? Text(JsonElement line, string name) => line.GetProperty(name).GetString();

    [Fact]
    public async Task Each_run_adds_one_line_and_the_summary_holds_the_same()
    {
        using var ground = Ground();
        // Long enough that its memory is seen.
        ground.Write("then-unit.sh", "sleep 0.5\n");
        ground.CommitAll("runs");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero));

        var first = await ground.Run(time);

        Assert.True(first.Exit == 0, first.ToString());
        var line = Assert.Single(Lines(ground));
        Assert.True(JsonElement.DeepEquals(line, InSummary(ground)), $"{line}\n{InSummary(ground)}");
        Assert.Equal(("testwalk.run/1", "ok"), (Text(line, "schema"), Text(line, "result")));
        Assert.Equal(time.GetUtcNow(), line.GetProperty("time").GetDateTimeOffset());
        Assert.Contains($"run {Text(line, "run")}", first.Stderr);
        var head = ground.Git("rev-parse", "HEAD").Trim();
        Assert.Equal((head, head, false), (Text(line, "commit"), Text(line, "base"), line.GetProperty("dirty").GetBoolean()));
        Assert.Equal((TestAdapters.Version, (string?)null), (Text(line, "testwalk"), Text(line, "statewalk")));
        Assert.Equal((Environment.MachineName, Environment.ProcessorCount), (Text(line, "host"), line.GetProperty("cores").GetInt32()));
        Assert.Equal("""{"mode":"run","tiers":null,"selected":0}""", line.GetProperty("selection").GetRawText());
        var processor = line.GetProperty("tiers")[0].GetProperty("processorSeconds");
        Assert.Equal(OperatingSystem.IsLinux() ? JsonValueKind.Number : JsonValueKind.Null, processor.ValueKind);
        Assert.Equal("""{"name":"unit","result":"ok","tests":2,"passed":2,"failed":0,"skipped":1,"flaky":0,"seconds":0.75,"wallSeconds":0,"leftOut":null,"firstFailureSeconds":null,"lastFailureSeconds":null,"processorSeconds":""" + processor.GetRawText() + "}",
            line.GetProperty("tiers")[0].GetRawText());
        Assert.Equal("""[{"tier":"slow","why":"named-only, and not named with --tier","models":0}]""", line.GetProperty("notRun").GetRawText());
        var peak = line.GetProperty("peakMemoryMb");
        if (OperatingSystem.IsLinux()) Assert.True(peak.GetInt32() > 0);
        else Assert.Equal(JsonValueKind.Null, peak.ValueKind);

        ground.Write("new.txt", "");
        await ground.Run(time, "--tier", "slow");

        Assert.Equal(2, Lines(ground).Length);
        Assert.True(Lines(ground)[1].GetProperty("dirty").GetBoolean());
        Assert.Equal("""{"mode":"run","tiers":["slow"],"selected":0}""", Lines(ground)[1].GetProperty("selection").GetRawText());
        Assert.Equal(["unit", "web"], Lines(ground)[1].GetProperty("notRun").EnumerateArray().Select(t => Text(t, "tier")));
    }

    [Fact]
    public async Task Without_history_no_line_is_written_and_the_summary_still_holds_it()
    {
        using var ground = Ground();

        await ground.Run("--no-history");

        Assert.Null(RunFile(ground));
        Assert.Equal("ok", Text(InSummary(ground), "result"));
    }

    [Fact]
    public async Task A_failing_tests_name_is_not_in_the_line_and_the_tier_it_kept_from_running_is()
    {
        using var ground = Ground(RunnerGround.Tier("unit", "  select \"{select}\"\n") + RunnerGround.Tier("web"));
        ground.Cases("unit", "adds passed 0.5", "breaks failed 0.25");

        await ground.Run();
        var select = await ground.Run("--select", "breaks");

        Assert.True(select.Exit == 1, select.ToString());
        Assert.DoesNotContain("breaks", await File.ReadAllTextAsync(RunFile(ground)!, CancellationToken.None));
        var lines = Lines(ground);
        Assert.Equal((1, 1), (lines[0].GetProperty("tiers")[0].GetProperty("failed").GetInt32(), lines[0].GetProperty("tiers")[0].GetProperty("passed").GetInt32()));
        Assert.Equal("""[{"tier":"web","why":"the run ended before it","models":0}]""", lines[0].GetProperty("notRun").GetRawText());
        Assert.Equal(1, lines[1].GetProperty("selection").GetProperty("selected").GetInt32());
    }

    [Fact]
    public async Task A_file_that_cannot_be_written_is_a_line_and_not_a_failure()
    {
        using var ground = Ground();
        await ground.Run();
        var file = RunFile(ground)!;
        File.Delete(file);
        Directory.CreateDirectory(file);

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("the run's record was not written to", output.Stderr);
    }

    [Fact]
    public async Task Stats_show_each_tier_and_compare_a_commit_with_head()
    {
        using var ground = Ground();
        await ground.Run();
        var file = RunFile(ground)!;
        File.Delete(file);
        var ct = CancellationToken.None;
        var old = ground.Git("rev-parse", "HEAD").Trim();
        ground.Write("more.txt", "");
        ground.CommitAll("runs");
        var head = ground.Git("rev-parse", "HEAD").Trim();
        foreach (var record in new[]
        {
            RunHistoryTests.Record(1, old, wall: 10), RunHistoryTests.Record(2, old, wall: 12), RunHistoryTests.Record(3, old, wall: 99, dirty: true),
            RunHistoryTests.Record(48, head, wall: 5.5), RunHistoryTests.Record(49, head, wall: 1, result: "fail", first: 0.25, last: 0.75),
            RunHistoryTests.Record(50, head, wall: 1, mode: RunSelection.Fast), RunHistoryTests.Record(51, head, wall: 1, selected: 1),
        }) await RunHistory.AppendAsync(file, record, ct);

        var all = (await ground.Run("stats", "--json")).Json;
        Assert.Equal((5, 2), (all.GetProperty("runs").GetInt32(), all.GetProperty("partRuns").GetInt32()));
        Assert.Equal((11.0, 1), (all.GetProperty("tiers")[0].GetProperty("medianWallSeconds").GetDouble(), all.GetProperty("tiers")[0].GetProperty("failed").GetInt32()));
        Assert.Equal(JsonValueKind.Null, all.GetProperty("compare").ValueKind);
        const string medians = """{"redRuns":1,"medianFirstSeconds":0.25,"medianLastSeconds":0.75}""";
        Assert.Equal(medians, all.GetProperty("tiers")[0].GetProperty("failures").GetRawText());
        Assert.Equal(medians, Assert.Single(all.GetProperty("wholeRuns").EnumerateArray()).GetProperty("failures").GetRawText());

        Assert.Equal(2, (await ground.Run("stats", "--json", "--since", "2026-12-02")).Json.GetProperty("runs").GetInt32());

        var compared = (await ground.Run("stats", "--since", old[..10], "--json")).Json.GetProperty("compare");
        Assert.Equal((old, 2, 1), Side(compared.GetProperty("before")));
        Assert.Equal((head, 2, 0), Side(compared.GetProperty("after")));

        var text = await ground.Run("stats", "--since", old);
        Assert.True(text.Exit == 0, text.ToString());
        Assert.Contains("11.00 s -> 5.50 s", text.Stdout);
        Assert.Contains("-50%", text.Stdout);
        Assert.Matches(@"\(run\) +box +8 +1 +0\.25 s +0\.75 s\n", text.Stdout.ReplaceLineEndings("\n"));
        Assert.Matches(@"unit +box +8 +1 +0\.25 s +0\.75 s\n", text.Stdout.ReplaceLineEndings("\n"));
        Assert.Contains($"1 runs of {old[..12]} had a changed tree", text.Stdout);

        Assert.Equal(CheckExitCodes.Usage, (await ground.Run("stats", "--since", "no-such-ref")).Exit);

        static (string?, int, int) Side(JsonElement side) => (Text(side, "commit"), side.GetProperty("runs").GetInt32(), side.GetProperty("dirty").GetInt32());
    }

    [Fact]
    public async Task Stats_at_a_commit_prints_the_commands_and_starts_nothing()
    {
        using var ground = Ground();
        var old = ground.Git("rev-parse", "HEAD").Trim();
        var empty = ground.Git("rev-list", "--max-parents=0", "HEAD").Trim();

        var output = await ground.Run("stats", "--at", "HEAD", empty);

        Assert.True(output.Exit == 0, output.ToString());
        var lines = output.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith($"# HEAD: {old[..12]} of 2026-01-01", lines[0]);
        Assert.Contains("worktree add --detach", lines[1]);
        Assert.Contains($"-at-{old[..12]}", lines[2]);
        Assert.Contains("&& testwalk)", lines[2]);
        Assert.Contains("worktree remove", lines[3]);
        Assert.Contains($"testwalk stats --since {old[..12]}", lines[4]);
        Assert.StartsWith("# it has no testwalk.kdl", lines[6]);
        Assert.Single(ground.Git("worktree", "list").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.False(Directory.Exists(ground.Ledgers) && Directory.GetFiles(ground.Ledgers).Length > 0);
        Assert.Null(RunFile(ground));

        Assert.Equal(CheckExitCodes.Usage, (await ground.Run("stats", "--at")).Exit);
        Assert.Equal(CheckExitCodes.Usage, (await ground.Run("stats", "--at", "no-such-ref")).Exit);
    }

    [Fact]
    public async Task The_line_counts_flakes_and_models_and_names_the_statewalk()
    {
        const string driver = """
            import json, os, sys
            for line in sys.stdin:
                req = json.loads(line)
                op, rid = req["op"], req["id"]
                if op == "hello": out = [{"driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"]}]
                elif op == "list": out = [{"tests": [{"id": "wobbly"}]}]
                elif op == "run":
                    again = os.path.exists("flaky-wobbly")
                    open("flaky-wobbly", "w").close()
                    out = [{"op": "event", "test": "wobbly", "outcome": "pass" if again else "fail", "seconds": 0.01}, {"op": "done", "exitCode": 0}]
                else: break
                for o in out: print(json.dumps({"id": rid, "op": op, **o}), flush=True)
            """;
        using var ground = Ground("""
            tier "unit" { driver-command "python3" "driver.py"; }
            tier "models" {
              statewalk "check" "design.kdl"
            }
            """);
        ground.Write("driver.py", driver);
        ground.Write("design.kdl", """
            model "lamp" kind="concept"
            fixture "dark-room"

            actor "ann" role="user"

            machine "Lamp" {
                state "Off" initial=#true
                state "On"

                instance "l1" initial="Off"

                action "turn_on" {
                    move from="Off" to="On"
                    roles "user"
                }
                action "turn_off" {
                    move from="On" to="Off"
                    roles "user"
                }
            }
            """);

        var output = await ground.Run();

        var line = Assert.Single(Lines(ground));
        Assert.Equal(1, line.GetProperty("tiers")[0].GetProperty("flaky").GetInt32());
        Assert.True(line.GetProperty("models").ValueKind == JsonValueKind.Object, output.ToString());
        Assert.True(Version.TryParse(Text(line, "statewalk")!.Split('+', '-')[0], out _), line.ToString());

        await ground.Run("fast", "--all");

        var fast = Lines(ground)[1];
        Assert.Equal("fast", Text(fast.GetProperty("selection"), "mode"));
        Assert.Equal("""[{"tier":"unit","why":"it has no fast check","models":0}]""", fast.GetProperty("notRun").GetRawText());
    }
}
