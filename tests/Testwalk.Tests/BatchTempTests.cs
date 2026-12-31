using System.Text;
using Testwalk.Engine;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Tests;

/// <summary>
/// The temporary directory of a batch: short enough for a socket however testwalk's own directories are named, the user's alone,
/// and gone after the run, also one that was stopped or killed. The built tool runs with a <c>TMPDIR</c> as fleet-run gives it.
/// Not of the Integration tier, so that they also run on macOS, whose limit is the smaller one.
/// </summary>
public sealed class BatchTempTests
{
    // What .NET makes of a named pipe with a 40 character name.
    private const string Pipe = "CoreFxPipe_0123456789012345678901234567890123456789";

    // Lists one test; its run opens the pipe as a socket, notes where, and then holds while there is a file `hold`.
    private const string Driver = """
        import json, os, socket, stat, sys, time
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"] + sys.argv[1:]})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": "a"}]})
            elif op == "run":
                tmp = os.environ["TMPDIR"]
                said = None
                pipe = socket.socket(socket.AF_UNIX)
                try: pipe.bind(os.path.join(tmp, "PIPE"))
                except OSError as e: said = str(e) + ": " + tmp
                with open("seen.new", "w") as f:
                    f.write("\n".join([tmp, oct(stat.S_IMODE(os.stat(tmp).st_mode)), oct(stat.S_IMODE(os.stat(os.path.dirname(tmp)).st_mode))]))
                os.rename("seen.new", "seen")
                while os.path.exists("hold"): time.sleep(0.02)
                send({"id": rid, "op": "event", "test": "a", "outcome": "fail" if said else "pass", "seconds": 0.01, "message": said})
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    [UnixTheory]
    [InlineData("")]
    [InlineData(" \"parallel\"")]
    public async Task A_batch_opens_a_named_pipe_with_a_40_character_name(string parallel)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = new FleetTemp();
        using var ground = Ground(parallel);
        await using var run = Start(ground, temp.Path);

        var exit = await run.Exited(limit.Token);

        Assert.True(exit == 0, run.Tail());
        var seen = Seen(ground);
        Assert.StartsWith(temp.Path + "/", seen[0], StringComparison.Ordinal);
        Assert.Equal(["0o700", "0o700"], seen[1..]);
        Assert.DoesNotContain(run.Lines, l => l.Contains("TMPDIR", StringComparison.Ordinal));
        AssertGone(seen[0]);
    }

    [UnixFact]
    public async Task A_stopped_run_leaves_no_temporary_directory()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = new FleetTemp();
        using var ground = Ground(" \"parallel\"");
        ground.Write("hold", "");
        await using var run = Start(ground, temp.Path);
        var tmp = await HeldAsync(ground, run, limit.Token);

        var exit = await run.Stop(limit.Token);

        Assert.True(exit == CheckExitCodes.Unreadable, run.Tail());
        AssertGone(tmp);
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    [UnixFact]
    public async Task The_temporary_directory_of_a_killed_run_goes_with_the_next_reap()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = new FleetTemp();
        using var ground = Ground(" \"parallel\"");
        ground.Write("hold", "");
        await using var run = Start(ground, temp.Path);
        var tmp = await HeldAsync(ground, run, limit.Token);

        run.SignalAlone(9);
        await run.Exited(limit.Token);
        Assert.True(Directory.Exists(tmp), "the kill took the directory; nothing is left to reap");
        var reap = await ground.Run("reap");

        Assert.True(reap.Exit == 0, reap.ToString());
        AssertGone(tmp);
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    [UnixFact]
    public async Task A_TMPDIR_with_no_room_for_a_socket_is_said_with_both_lengths_before_the_tests_and_tmp_is_used()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var temp = new FleetTemp();
        using var ground = Ground(" \"parallel\"");
        var deep = Path.Combine(temp.Path, new string('d', 60));
        Directory.CreateDirectory(deep);
        await using var run = Start(ground, deep);

        var exit = await run.Exited(limit.Token);

        Assert.True(exit == 0, run.Tail());
        var seen = Seen(ground);
        Assert.StartsWith("/tmp/tw-", seen[0], StringComparison.Ordinal);
        Assert.Equal(["0o700", "0o700"], seen[1..]);
        AssertGone(seen[0]);
        var lines = run.Lines.ToList();
        var said = lines.FindIndex(l => l.Contains($"{Encoding.UTF8.GetByteCount(deep)} bytes", StringComparison.Ordinal));
        Assert.True(said >= 0, run.Tail());
        Assert.Contains($"at most {(OperatingSystem.IsMacOS() ? 34 : 38)}", lines[said], StringComparison.Ordinal);
        Assert.True(said < lines.FindIndex(l => l.Contains("tests listed", StringComparison.Ordinal)), run.Tail());
        Assert.Single(lines, l => l.Contains("TMPDIR", StringComparison.Ordinal));
    }

    private static RunnerGround Ground(string arguments)
    {
        var ground = RunnerGround.Create($"tier \"unit\" {{\n  driver-command \"python3\" \"driver.py\"{arguments}\n}}\n");
        ground.Write("driver.py", Driver.Replace("PIPE", Pipe, StringComparison.Ordinal));
        return ground;
    }

    private static WorktrackProcess Start(RunnerGround ground, string temp) => WorktrackProcess.Start("testwalk", ["--slots", "1"], new Dictionary<string, string>
    {
        ["HOME"] = ground.Home,
        ["TMPDIR"] = temp,
        ["TESTWALK_TMAN"] = "off",
        ["TESTWALK_CHECKS"] = "off",
        [TestRun.ReportsVariable] = ground.Caller,
    }, ground.Repo);

    private static string[] Seen(RunnerGround ground) => ground.Read("seen").Split('\n');

    /// <summary>The batch's temporary directory, once its test holds.</summary>
    private static async Task<string> HeldAsync(RunnerGround ground, WorktrackProcess run, CancellationToken ct)
    {
        var ended = run.Exited(ct);
        while (!ground.Exists("seen"))
        {
            Assert.False(ended.IsCompleted, $"the run ended before its test held:\n{run.Tail()}");
            await Task.Delay(20, ct);
        }
        return Seen(ground)[0];
    }

    // The batch's own directory and the run's, which held those of all its batches.
    private static void AssertGone(string tmp)
    {
        Assert.False(Directory.Exists(tmp), $"{tmp} outlived the run");
        Assert.False(Directory.Exists(Path.GetDirectoryName(tmp)), $"{Path.GetDirectoryName(tmp)} outlived the run");
    }

    /// <summary>A <c>TMPDIR</c> as fleet-run makes one: <c>/tmp/fr.XXXXXX/t</c>.</summary>
    private sealed class FleetTemp : IDisposable
    {
        private readonly string _root = $"/tmp/fr.{Guid.NewGuid().ToString("N")[..6]}";

        public FleetTemp() => Directory.CreateDirectory(Path);

        public string Path => _root + "/t";

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
