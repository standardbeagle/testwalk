using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Testwalk.Batching;
using Testwalk.Config;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Tests;

/// <summary>What the room file says, and what a gap in the clock is.</summary>
[Trait("Tier", "Unit")]
public sealed class RoomTests
{
    private static readonly SlotCost Cost = new(2, 1000);

    [Theory]
    [InlineData("""{"cores": 4}""", 2)]
    [InlineData("""{"memMb": 1999}""", 1)]
    [InlineData("""{"cores": 100, "memMb": 100000}""", 8)]
    [InlineData("""{"cores": 8, "memMb": 0}""", 0)]
    [InlineData("""{"cores": 0}""", 0)]
    [InlineData("""{"cores": 1}""", 1)]
    [InlineData("""{"cores": 0.5, "memMb": 100}""", 1)]
    [InlineData("""{}""", 8)]
    public void The_room_is_what_fits_both_and_never_more_than_the_run_had(string said, int slots)
    {
        using var temp = new TempDir();
        var path = System.IO.Path.Combine(temp.Path, "room");
        File.WriteAllText(path, said);
        var file = new RoomFile(path);
        file.Read();

        Assert.Equal(slots, file.Now.Fit(8, Cost));
    }

    [Fact]
    public void A_file_that_cannot_be_read_changes_nothing_and_none_is_no_limit()
    {
        using var temp = new TempDir();
        var path = System.IO.Path.Combine(temp.Path, "room");
        var file = new RoomFile(path);
        Assert.False(file.Read());
        File.WriteAllText(path, """{"cores": 2, "now": true}""");
        Assert.True(file.Read());
        Assert.False(file.Read());

        foreach (var broken in new[] { "", "{\"cores\":", "[]", """{"cores": "many"}""", """{"memMb": -1}""" })
        {
            File.WriteAllText(path, broken);
            Assert.False(file.Read());
            Assert.Equal(new Room(2, null, true), file.Now);
        }
        File.Delete(path);
        Assert.True(file.Read());
        Assert.Equal(Room.Unlimited, file.Now);
    }

    [LinuxFact]
    public void It_says_who_follows_until_the_end_and_leaves_another_s_word()
    {
        using var temp = new TempDir();
        var follows = System.IO.Path.Combine(temp.Path, "run.7.follows");
        var file = new RoomFile(System.IO.Path.Combine(temp.Path, "run.7.room"));
        // What a killed run left behind is replaced.
        File.WriteAllText(follows, """{"pid":1,"startTicks":1}""");
        using (var mine = file.Follow())
        {
            Assert.Null(mine.Failed);
            var said = JsonDocument.Parse(File.ReadAllText(follows)).RootElement;
            Assert.Equal(Environment.ProcessId, said.GetProperty("pid").GetInt32());
            Assert.Equal(ProcFs.Stat(Environment.ProcessId)!.StartTime, said.GetProperty("startTicks").GetInt64());
        }
        Assert.Empty(Directory.GetFiles(temp.Path));

        const string another = """{"pid":2,"startTicks":2}""";
        using (file.Follow()) File.WriteAllText(follows, another);
        Assert.Equal(another, File.ReadAllText(follows));
    }

    [LinuxFact]
    public void Nobody_to_say_it_to_is_silent_and_a_place_that_cannot_be_written_has_a_reason()
    {
        using var temp = new TempDir();
        using (var none = new RoomFile(null).Follow()) Assert.Null(none.Failed);
        using (var nowhere = new RoomFile(System.IO.Path.Combine(temp.Path, "gone", "run.room")).Follow()) Assert.NotNull(nowhere.Failed);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public async Task Time_the_process_did_not_have_is_counted_and_a_late_look_is_not()
    {
        var time = new FakeTimeProvider();
        var stall = TimeSpan.Zero;
        using var lost = new LostTime(time, new LivePressure(() => stall));
        await Pass(TimeSpan.FromSeconds(3), 20);
        stall += TimeSpan.FromSeconds(7);
        await Pass(TimeSpan.FromSeconds(1), 5);
        Assert.Equal((TimeSpan.Zero, TimeSpan.Zero), (lost.Total, lost.Stall));
        stall += TimeSpan.FromMinutes(9);
        await Pass(TimeSpan.FromHours(3), 1);
        await Pass(TimeSpan.FromSeconds(1), 5);
        Assert.InRange(lost.Total, TimeSpan.FromHours(3) - TimeSpan.FromSeconds(1), TimeSpan.FromHours(3) + TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromMinutes(9), lost.Stall);

        async Task Pass(TimeSpan step, int times)
        {
            for (var i = 0; i < times; i++)
            {
                time.Advance(step);
                await Task.Delay(5);
            }
        }
    }

    [Fact]
    public async Task A_freeze_that_ends_with_the_wait_for_room_is_counted_once()
    {
        var time = new FrozenTime();
        using var lost = new LostTime(time);
        var room = new TaskCompletionSource();
        var idle = lost.IdleAsync(room.Task);
        // Thawed, the process sees the room before its next look at the clock is due.
        time.Freeze(TimeSpan.FromHours(3));
        room.SetResult();
        var (waited, _) = await idle;
        // So few seconds that a look which comes late on a busy host takes none of them for a freeze.
        for (var i = 0; i < 3; i++)
        {
            time.Timers.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }
        Assert.InRange(waited + lost.Total, TimeSpan.FromHours(3), TimeSpan.FromHours(3) + TimeSpan.FromSeconds(1));
    }

    // A clock that goes on while no timer fires, as for a process that is frozen.
    private sealed class FrozenTime : TimeProvider
    {
        private TimeSpan _frozen;

        public FakeTimeProvider Timers { get; } = new();

        public void Freeze(TimeSpan time) => _frozen += time;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Timers.GetUtcNow().UtcTicks + _frozen.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => Timers.CreateTimer(callback, state, dueTime, period);
    }

    [Fact]
    public async Task A_gap_in_the_clock_is_not_silence_and_silence_is()
    {
        var time = new FakeTimeProvider();
        using var silence = new Silence(TimeSpan.FromMinutes(10), time);
        await Pass(TimeSpan.FromHours(3), 1);
        await Pass(TimeSpan.FromSeconds(1), 580);
        Assert.False(silence.Token.IsCancellationRequested);
        silence.Heard();
        await Pass(TimeSpan.FromSeconds(1), 590);
        Assert.False(silence.Token.IsCancellationRequested);
        await Pass(TimeSpan.FromSeconds(1), 15);
        Assert.True(silence.Token.IsCancellationRequested);

        async Task Pass(TimeSpan step, int times)
        {
            for (var i = 0; i < times; i++)
            {
                time.Advance(step);
                await Task.Delay(1);
            }
        }
    }
}

/// <summary>A real run whose room is taken back and given again while it runs.</summary>
[Trait("Tier", "Integration")]
public sealed class RoomRunTests
{
    // Every test notes that it began and that it ended. w0 and w1 wait while the file `hold` is there; r0 is reported twice,
    // passes the first time, waits in between, and fails the second time. With a file `limit` a test that waits gives up after 4 s
    // of the clock's time, and fails.
    private const string Driver = """
        import json, os, subprocess, sys, time
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        def note(w):
            with open("log", "a") as f: f.write(w + "\n")
        tests = [{"id": i, "group": g} for i, g in [("a0", "a"), ("w0", "a"), ("b0", "b"), ("w1", "b"), ("c0", "c"), ("d0", "d")]]
        if os.path.exists("twice"): tests = [{"id": "r0", "group": "r", "repeats": open("twice").read() != "undeclared"}]
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"] + PARALLEL})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": tests})
            elif op == "run":
                assert os.environ["TMAN_ROOM_FILE"] == ""
                for i in req["ids"]:
                    if i[0] == "r": send({"id": rid, "op": "event", "test": i, "outcome": "pass", "seconds": 1})
                    if i[0] == "w" and os.path.exists("child"):
                        note("child " + str(subprocess.Popen(["sh", "-c", open("child").read()], start_new_session=True, env={"PATH": os.environ["PATH"]}, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).pid))
                    note("begin " + i)
                    began, late = time.monotonic(), False
                    while i[0] in "wr" and os.path.exists("hold") and not late:
                        time.sleep(0.02)
                        late = os.path.exists("limit") and time.monotonic() - began > 4
                    if late: note("late " + i)
                    note("end " + i)
                    send({"id": rid, "op": "event", "test": i, "outcome": "fail" if i[0] == "r" or late else "pass", "seconds": 15})
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    private static RunnerGround Ground(bool parallel = true, string plan = "", string tier = "")
    {
        var ground = RunnerGround.Create($"{plan}tier \"unit\" {{\n  driver-command \"python3\" \"driver.py\"\n{tier}}}\n");
        ground.Write("driver.py", Driver.Replace("PARALLEL", parallel ? "[\"parallel\"]" : "[]"));
        ground.Write("hold", "");
        ground.Write("log", "");
        ground.Room = Path.Combine(ground.Root, "room");
        return ground;
    }

    internal static void Say(RunnerGround ground, object room)
    {
        File.WriteAllText(ground.Room + ".new", JsonSerializer.Serialize(room));
        File.Move(ground.Room + ".new", ground.Room!, overwrite: true);
    }

    internal static string[] Log(RunnerGround ground, string word) =>
        [.. ground.Read("log").Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.StartsWith(word + " ", StringComparison.Ordinal)).Select(l => l[(word.Length + 1)..])];

    internal static async Task Until(Task run, Func<bool> what)
    {
        for (var i = 0; i < 1500 && !run.IsCompleted; i++)
        {
            if (what()) return;
            await Task.Delay(20);
        }
        Assert.Fail($"never came; the run: {run.Status}");
    }

    private static bool AllDead(RunnerGround ground) => !System.Diagnostics.Process.GetProcessesByName("python3")
        .Any(p => { try { return File.ReadAllText($"/proc/{p.Id}/cmdline").Contains("driver.py") && new FileInfo($"/proc/{p.Id}/cwd").LinkTarget == ground.Repo; } catch (Exception) { return false; } });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task All_room_taken_at_once_holds_no_process_and_only_what_had_not_reported_runs_again(bool parallel)
    {
        using var ground = Ground(parallel);
        var run = ground.Run("--slots", "2");
        await Until(run, () => Log(ground, "begin").Contains("w0") && (!parallel || Log(ground, "begin").Contains("w1")));

        // It says that it follows, also while it waits with nothing, and no longer once it has ended.
        var follows = Path.ChangeExtension(ground.Room!, "follows");
        Assert.True(File.Exists(follows));
        Say(ground, new { cores = 0, now = true });
        await Until(run, () => AllDead(ground));
        await Task.Delay(300);
        Assert.False(run.IsCompleted);
        Assert.True(AllDead(ground));
        Assert.True(File.Exists(follows));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        File.Delete(ground.Room!);
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.False(File.Exists(follows));
        Assert.Contains("YIELD ", output.Stderr);
        Assert.Contains("ROOM 0 of ", output.Stderr);
        Assert.DoesNotContain("VOID", output.Stderr);
        // Each test ended once; only the ones stopped in the middle began twice.
        Assert.Equal(["a0", "b0", "c0", "d0", "w0", "w1"], Log(ground, "end").Order(StringComparer.Ordinal));
        Assert.Equal(parallel ? ["w0", "w1"] : ["w0"], Log(ground, "begin").GroupBy(i => i).Where(g => g.Count() == 2).Select(g => g.Key).Order(StringComparer.Ordinal));
        Assert.Equal(6, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    // The child is a shell in a session of its own that goes on starting more, each in a session of its own too: what it
    // starts while it is being stopped has to go as well. None holds the run's mark, so its teardown is not what ends them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_stopped_test_started_in_a_session_of_its_own_gives_its_room_back_too(bool parallel)
    {
        using var ground = Ground(parallel);
        var nap = $"120.{Random.Shared.Next(100_000_000, 1_000_000_000)}";
        ground.Write("child", $"i=0; while [ $i -lt 400 ]; do setsid sleep {nap} & i=$((i+1)); sleep 0.01; done; wait");
        var run = ground.Run("--slots", "2");
        var shells = parallel ? 2 : 1;
        await Until(run, () => Log(ground, "begin").Contains("w0") && (!parallel || Log(ground, "begin").Contains("w1")) && Living(nap).Length >= 5 * shells);
        Assert.Equal(shells, Log(ground, "child").Length);

        Say(ground, new { cores = 0, now = true });
        await Until(run, () => AllDead(ground));
        await Task.Delay(300);
        Assert.True(Living(nap).Length == 0, $"{string.Join(", ", Living(nap))} still runs");
        Assert.False(run.IsCompleted);
        File.Delete(Path.Combine(ground.Repo, "child"));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        File.Delete(ground.Room!);
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(6, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_time_out_in_a_pause_is_no_failure_and_what_had_not_reported_runs_again(bool parallel)
    {
        using var ground = Ground(parallel, tier: "  flake-retries 0\n");
        ground.Write("limit", "");
        using var run = PausedRun.Start(ground, "--slots", "2");
        await Until(run.Ended, () => Log(ground, "begin").Contains("w0") && (!parallel || Log(ground, "begin").Contains("w1")));

        await run.PauseAsync(TimeSpan.FromSeconds(8));
        await Until(run.Ended, () => Log(ground, "late").Length == (parallel ? 2 : 1));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        var output = await run.Ended;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Empty(output.Events);
        Assert.Contains("the run was paused", output.Stderr);
        Assert.DoesNotContain("VOID", output.Stderr);
        string[] twice = [.. Log(ground, "begin").GroupBy(i => i).Where(g => g.Count() == 2).Select(g => g.Key).Order(StringComparer.Ordinal)];
        Assert.True(twice.SequenceEqual(parallel ? ["w0", "w1"] : ["w0"]), $"{string.Join(' ', twice)} began twice\n{ground.Read("log")}\n{output}");
        Assert.Equal(6, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    // Its first report stood when the run was paused; the second is a failure that may be the pause's, so neither counts.
    [Fact]
    public async Task A_test_that_passed_before_the_pause_and_fails_after_it_runs_again_though_its_driver_did_not_say_it_repeats()
    {
        using var ground = Ground(tier: "  flake-retries 0\n");
        ground.Write("twice", "undeclared");
        ground.Write("limit", "");
        using var run = PausedRun.Start(ground, "--slots", "2");
        await Until(run.Ended, () => Log(ground, "begin").Contains("r0"));

        await run.PauseAsync(TimeSpan.FromSeconds(8));
        await Until(run.Ended, () => Log(ground, "late").Length == 1);
        File.Delete(Path.Combine(ground.Repo, "hold"));
        var output = await run.Ended;

        // It fails the second time without a pause too, and that failure is told.
        Assert.True(output.Exit == 1, output.ToString());
        Assert.Equal(["r0", "r0"], Log(ground, "begin"));
        Assert.Single(output.Events);
    }

    // Every process with the word in its command line, the shell that starts the sleeps among them.
    internal static int[] Living(string word) => [.. Testwalk.Runs.ProcFs.Pids().Where(pid =>
    {
        try { return File.ReadAllText($"/proc/{pid}/cmdline").Contains(word, StringComparison.Ordinal) && Testwalk.Runs.ProcFs.Stat(pid) is { HasEnded: false }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    })];

    [Fact]
    public async Task A_test_that_comes_twice_and_was_stopped_between_the_two_is_not_taken_for_passed()
    {
        using var ground = Ground();
        ground.Write("twice", "");
        var run = ground.Run("--slots", "2");
        await Until(run, () => Log(ground, "begin").Contains("r0"));

        Say(ground, new { cores = 0, now = true });
        await Until(run, () => AllDead(ground));
        Assert.False(run.IsCompleted);
        Assert.Empty(Log(ground, "end"));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        File.Delete(ground.Room!);
        var output = await run;

        Assert.True(output.Exit == 1, output.ToString());
        Assert.Contains("0 of 1 tests had reported, 1 queued again", output.Stderr);
        Assert.NotEmpty(Log(ground, "end"));
    }

    [Fact]
    public async Task Waiting_for_room_is_not_the_tier_s_time_and_a_squeezed_tier_is_not_measured_again()
    {
        using var ground = Ground(plan: "tolerance 1\n", tier: "  budget \"1s\"\n");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // The host stalls only while there is no room.
        var idle = Path.Combine(ground.Root, "idle");
        var run = ground.Run(TimeProvider.System, new LivePressure(() => TimeSpan.FromSeconds(File.Exists(idle) ? 4 : 0)), "--slots", "2");
        await Until(run, () => Log(ground, "begin").Contains("w0") && Log(ground, "begin").Contains("w1"));
        await Task.Delay(1500);
        Say(ground, new { cores = 0, now = true });
        await Until(run, () => AllDead(ground));
        await Task.Delay(2000);
        File.WriteAllText(idle, "");
        await Task.Delay(2000);
        File.Delete(Path.Combine(ground.Repo, "hold"));
        File.Delete(ground.Room!);
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.DoesNotContain("re-measuring", output.Stderr);
        Assert.Contains("less room than it could use", output.Stderr);
        Assert.Contains("load 1.00 (stall 0%)", output.Stderr);
        Assert.Equal(6, Log(ground, "end").Length);
        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement;
        var wall = summary.GetProperty("tiers")[0].GetProperty("wallSeconds").GetDouble();
        Assert.InRange(wall, 0.1, clock.Elapsed.TotalSeconds - 3.5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Room_taken_at_a_piece_s_end_lets_what_runs_come_to_its_end(bool parallel)
    {
        using var ground = Ground(parallel);
        var run = ground.Run("--slots", "2");
        await Until(run, () => Log(ground, "begin").Contains("w0") && (!parallel || Log(ground, "begin").Contains("w1")));

        Say(ground, new { cores = 0, memMb = 0 });
        await Task.Delay(1500);
        File.Delete(Path.Combine(ground.Repo, "hold"));
        await Until(run, () => AllDead(ground));
        await Task.Delay(300);
        Assert.False(run.IsCompleted);
        Assert.Equal(parallel ? ["a0", "b0", "w0", "w1"] : ["a0", "w0"], Log(ground, "end").Order(StringComparer.Ordinal));
        Say(ground, new { cores = 2 });
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.DoesNotContain("YIELD", output.Stderr);
        Assert.Contains(parallel ? "ROOM 1 of 2 slots" : "ROOM 1 of 1 slots", output.Stderr);
        Assert.Equal(6, Log(ground, "begin").Length);
        Assert.Equal(6, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }
}

/// <summary>A models tier whose room is taken back and given again while it runs; the tool its nodes run is a script.</summary>
[Trait("Tier", "Integration")]
public sealed class RoomModelsTests
{
    // Notes that a command began and ended. The one the file `hold` names waits while the file is there, with a child in a session of
    // its own, and with a directory that must not be there when it begins. The one the file `fail` names fails. With a file `wipe`
    // each removes its temporary directory. With a file `limit` the one that waits gives up after 4 s of the clock's time, and fails.
    private const string Kw = """
        #!/bin/sh
        cmd=$3 model=$5
        [ -z "$TMAN_ROOM_FILE" ] || exit 8
        echo "begin $cmd $model" >> log
        mkdir "$TMPDIR/mine" || exit 7
        [ ! -e wipe ] || rm -r "$TMPDIR"
        hold=$(cat hold 2>/dev/null)
        if [ "$hold" = "$cmd" ] || [ "$hold" = "$cmd $model" ]; then
          setsid sleep NAP &
          child=$!
          echo "held $cmd $model" >> log
          began=$(date +%s)
          while [ -e hold ]; do
            sleep 0.05
            if [ -e limit ] && [ $(($(date +%s) - began)) -gt 4 ]; then echo "late $cmd $model" >> log; late=1; break; fi
          done
          kill $child
        fi
        [ -e wipe ] || rmdir "$TMPDIR/mine"
        echo "end $cmd $model" >> log
        [ -z "$late" ] && [ "$(cat fail 2>/dev/null)" != "$cmd $model" ]
        """;

    private static RunnerGround Ground(string nap, string hold, string second = "conform", int slots = 2)
    {
        var ground = RunnerGround.Create($$"""
            tier "models" {
              slots {{slots}}
              build "chmod" "+x" "fake-kw"
              env "TESTWALK_KW" "{repo}/fake-kw"
              kw "check" "a.kw"
              kw "{{second}}" "a.kw"
              kw "check" "b.kw"
              kw "{{second}}" "b.kw"
              kw "check" "c.kw"
            }
            """);
        foreach (var model in new[] { "a.kw", "b.kw", "c.kw", "log" }) ground.Write(model, "");
        ground.Write("fake-kw", Kw.Replace("NAP", nap));
        ground.Write("hold", hold);
        ground.Room = Path.Combine(ground.Root, "room");
        return ground;
    }

    private static string Nap() => $"120.{Random.Shared.Next(100_000_000, 1_000_000_000)}";

    private static string[] All(string second = "conform") => ["check a.kw", "check b.kw", "check c.kw", $"{second} a.kw", $"{second} b.kw"];

    private static string[] Sorted(RunnerGround ground, string word) => [.. RoomRunTests.Log(ground, word).Order(StringComparer.Ordinal)];

    private static string[] Twice(RunnerGround ground) =>
        [.. RoomRunTests.Log(ground, "begin").GroupBy(i => i).Where(g => g.Count() > 1).Select(g => g.Key).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task All_room_taken_at_once_holds_no_process_and_only_the_command_that_ran_runs_again(int slots)
    {
        var nap = Nap();
        using var ground = Ground(nap, "conform", slots: slots);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var run = ground.Run(TimeProvider.System);
        await RoomRunTests.Until(run, () => RoomRunTests.Log(ground, "held").Length == slots);
        Assert.NotEmpty(RoomRunTests.Living(nap));

        var follows = Path.ChangeExtension(ground.Room!, "follows");
        Assert.True(File.Exists(follows));
        RoomRunTests.Say(ground, new { cores = 0, now = true });
        await RoomRunTests.Until(run, () => RoomRunTests.Living(nap).Length == 0);
        await Task.Delay(3000);
        Assert.Empty(RoomRunTests.Living(nap));
        Assert.False(run.IsCompleted);
        Assert.True(File.Exists(follows));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        File.Delete(ground.Room!);
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.False(File.Exists(follows));
        Assert.Contains("ROOM 0 of ", output.Stderr);
        Assert.Contains("1 of 2 commands had ended", output.Stderr);
        Assert.Equal(All(), Sorted(ground, "end"));
        Assert.Equal(slots == 2 ? ["conform a.kw", "conform b.kw"] : ["conform a.kw"], Twice(ground));
        Assert.Equal(5, TestRun.TestsRun(TestReport.Junit, ground.Caller));
        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement;
        Assert.InRange(summary.GetProperty("tiers")[0].GetProperty("wallSeconds").GetDouble(), 0.05, clock.Elapsed.TotalSeconds - 2.5);
    }

    [Fact]
    public async Task A_time_out_in_a_pause_is_no_failure_and_only_the_command_that_ran_runs_again()
    {
        using var ground = Ground(Nap(), "conform a.kw");
        ground.Write("limit", "");
        using var run = PausedRun.Start(ground);
        await RoomRunTests.Until(run.Ended, () => RoomRunTests.Log(ground, "held").Length == 1);

        await run.PauseAsync(TimeSpan.FromSeconds(8));
        await RoomRunTests.Until(run.Ended, () => RoomRunTests.Log(ground, "late").Length == 1);
        File.Delete(Path.Combine(ground.Repo, "hold"));
        var output = await run.Ended;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Empty(output.Events);
        Assert.Contains("the run was paused", output.Stderr);
        Assert.Contains("conform a.kw", Twice(ground));
        // It had ended before the one that waits began. Another model's may have been ending as the pause came, and then runs again too.
        Assert.DoesNotContain("check a.kw", Twice(ground));
        Assert.Equal(5, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Fact]
    public async Task Room_taken_without_haste_lets_the_command_end_and_starts_no_other()
    {
        var nap = Nap();
        using var ground = Ground(nap, "check");
        var run = ground.Run();
        await RoomRunTests.Until(run, () => RoomRunTests.Log(ground, "held").Length == 2);

        RoomRunTests.Say(ground, new { memMb = 0 });
        await Task.Delay(1500);
        File.Delete(Path.Combine(ground.Repo, "hold"));
        await RoomRunTests.Until(run, () => RoomRunTests.Log(ground, "end").Length == 2);
        await Task.Delay(1000);
        Assert.False(run.IsCompleted);
        Assert.Equal(["check a.kw", "check b.kw"], Sorted(ground, "begin"));
        RoomRunTests.Say(ground, new { cores = 1 });
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("ROOM 1 of 2 slots", output.Stderr);
        Assert.Equal(All(), Sorted(ground, "begin"));
        Assert.Equal(All(), Sorted(ground, "end"));
        Assert.Equal(5, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Fact]
    public async Task A_command_that_removes_its_temporary_directory_leaves_the_next_one_another()
    {
        using var ground = Ground(Nap(), "none");
        ground.Write("wipe", "");
        ground.Room = null;

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(All(), Sorted(ground, "end"));
    }

    [Fact]
    public async Task The_last_model_goes_on_in_the_slot_it_has_when_it_fits_in_the_room()
    {
        var nap = Nap();
        using var ground = Ground(nap, "conform b.kw");
        var run = ground.Run();
        await RoomRunTests.Until(run, () => RoomRunTests.Log(ground, "held").Length == 1 && RoomRunTests.Log(ground, "end").Length == 4);
        await Task.Delay(500);

        RoomRunTests.Say(ground, new { cores = 1, now = true });
        await Task.Delay(2500);
        Assert.NotEmpty(RoomRunTests.Living(nap));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("ROOM 1 of 2 slots", output.Stderr);
        Assert.Empty(Twice(ground));
        Assert.Equal(5, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Fact]
    public void What_a_stopped_command_wrote_beside_the_reports_is_not_the_next_try_s()
    {
        using var temp = new TempDir();
        var (mine, other) = (new Testwalk.Models.ModelCheck("run", ["a.kdl"], 3), new Testwalk.Models.ModelCheck("run", ["b.kdl"], 4));
        foreach (var check in new[] { mine, other })
        {
            File.WriteAllText(System.IO.Path.Combine(temp.Path, $"statewalk-coverage-{check.Slot}.json"), "{");
            Directory.CreateDirectory(System.IO.Path.Combine(temp.Path, $"statewalk-{check.Slot}", "out"));
        }

        Assert.Null(Testwalk.Models.ModelsTier.ForgetReports(temp.Path, mine));
        Assert.Null(Testwalk.Models.ModelsTier.ForgetReports(temp.Path, mine));

        Assert.Equal(["statewalk-4", "statewalk-coverage-4.json"], Directory.GetFileSystemEntries(temp.Path).Select(System.IO.Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // Ending `docker run` leaves its container: a command that runs one is let go to its end.
    [Fact]
    public async Task A_command_that_runs_a_container_comes_to_its_end_though_asked_at_once()
    {
        var nap = Nap();
        using var ground = Ground(nap, "verify", second: "verify");
        var run = ground.Run();
        await RoomRunTests.Until(run, () => RoomRunTests.Log(ground, "held").Length == 2);

        RoomRunTests.Say(ground, new { cores = 0, now = true });
        await Task.Delay(2500);
        Assert.NotEmpty(RoomRunTests.Living(nap));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        await RoomRunTests.Until(run, () => RoomRunTests.Log(ground, "end").Length == 4);
        await Task.Delay(1000);
        Assert.False(run.IsCompleted);
        Assert.DoesNotContain("check c.kw", RoomRunTests.Log(ground, "begin"));
        File.Delete(ground.Room!);
        var output = await run;

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Empty(Twice(ground));
        Assert.Equal(5, TestRun.TestsRun(TestReport.Junit, ground.Caller));
    }

    [Fact]
    public async Task What_had_failed_before_the_room_was_taken_stays_failed_and_is_told_once()
    {
        var nap = Nap();
        using var ground = Ground(nap, "conform");
        ground.Write("fail", "check a.kw");
        var run = ground.Run();
        await RoomRunTests.Until(run, () => RoomRunTests.Log(ground, "held").Length == 2);

        RoomRunTests.Say(ground, new { cores = 0, now = true });
        await RoomRunTests.Until(run, () => RoomRunTests.Living(nap).Length == 0);
        File.Delete(Path.Combine(ground.Repo, "fail"));
        File.Delete(Path.Combine(ground.Repo, "hold"));
        File.Delete(ground.Room!);
        var output = await run;

        Assert.True(output.Exit == 1, output.ToString());
        Assert.Single(output.Events, e => e.GetProperty("test").GetString() == "kw check a.kw");
        Assert.Equal(["conform a.kw", "conform b.kw"], Twice(ground));
    }
}

/// <summary>
/// testwalk as a process of its own on a <see cref="RunnerGround"/>, which can be paused as a scheduler pauses a run: it and all it
/// started get no time, and the clock goes on.
/// </summary>
internal sealed class PausedRun : IDisposable
{
    private const int Stop = 19, Continue = 18;

    private readonly System.Diagnostics.Process _process;

    private PausedRun(System.Diagnostics.Process process)
    {
        _process = process;
        Ended = EndedAsync();
    }

    public Task<RunnerOutput> Ended { get; }

    public static PausedRun Start(RunnerGround ground, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = ground.Repo, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(WorktrackProcess.Stem + ".dll");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // Its own ground, not the run or the scheduler this suite may be running under.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("TESTWALK_", StringComparison.Ordinal) || k.StartsWith("TMAN_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(name);
        start.Environment["HOME"] = ground.Home;
        start.Environment["TESTWALK_TMAN"] = "off";
        start.Environment[TestRun.ReportsVariable] = ground.Caller;
        return new PausedRun(System.Diagnostics.Process.Start(start)!);
    }

    public async Task PauseAsync(TimeSpan time)
    {
        // What a test has reported by now is read by testwalk before the pause, not after it.
        await Task.Delay(1000);
        ProcFs.Signal(_process.Id, Stop);
        var started = ProcFs.Descendants(_process.Id, bornSince: _process.Id);
        foreach (var child in started) ProcFs.Signal(child.Pid, Stop);
        await Task.Delay(time);
        foreach (var child in started) ProcFs.Signal(child.Pid, Continue);
        ProcFs.Signal(_process.Id, Continue);
    }

    private async Task<RunnerOutput> EndedAsync()
    {
        var stdout = _process.StandardOutput.ReadToEndAsync();
        var stderr = _process.StandardError.ReadToEndAsync();
        await _process.WaitForExitAsync();
        return new RunnerOutput(_process.ExitCode, await stdout, await stderr);
    }

    public void Dispose()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        _process.Dispose();
    }
}
