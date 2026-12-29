using Testwalk.Engine;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Tests;

/// <summary>
/// Nothing a run started outlives it, on every system testwalk runs on: neither what a tier's process still has below it, nor an
/// orphan in a session of its own, whichever way the run ends; nor does a directory it made.
/// </summary>
[Trait("Tier", "Leftover")]
public sealed class LeftoverTests
{
    // Says who runs: itself, a child, and a process of its own session whose parent has exited. The file appears whole.
    private const string Leaves = """
        import os, subprocess, sys, time
        NAP = [sys.executable, "-c", "import time; time.sleep(1000)"]
        QUIET = dict(stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        APART = dict(creationflags=0x00000008 | 0x00000200) if os.name == "nt" else dict(start_new_session=True)
        if sys.argv[1] == "orphan":
            print(subprocess.Popen(NAP, **QUIET, **APART).pid)
            sys.exit()
        child = subprocess.Popen(NAP, **QUIET)
        orphan = subprocess.run([sys.executable, __file__, "orphan"], capture_output=True, text=True, check=True).stdout.strip()
        with open("pids.tmp", "w") as f: f.write(f"{os.getpid()} {child.pid} {orphan}")
        os.replace("pids.tmp", "pids")
        if sys.argv[1] == "stay": time.sleep(1000)
        """;

    [Fact]
    public async Task A_run_that_ends_leaves_no_process()
    {
        using var ground = Ground("go");

        var run = await ground.Run();

        Assert.True(run.Exit == 0, run.ToString());
        AssertEnded(await Pids(ground, null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    [Fact]
    public async Task A_run_that_is_stopped_leaves_no_process()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stop = new CancellationTokenSource();
        using var ground = Ground("stay");
        var run = ground.RunUntil(stop.Token);
        var pids = await Pids(ground, run, deadline.Token);

        await stop.CancelAsync();
        var output = await run;

        Assert.True(output.Exit == CheckExitCodes.Unreadable, output.ToString());
        AssertEnded(pids);
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    [Fact]
    public async Task A_run_that_is_killed_leaves_no_process_once_the_next_one_has_begun()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var ground = Ground("stay");
        await using var runner = WorktrackProcess.Start("runner", [],
            new Dictionary<string, string> { ["HOME"] = ground.Home, [TestRun.ReportsVariable] = ground.Caller }, ground.Repo);
        var pids = await Pids(ground, runner.Exited(deadline.Token), deadline.Token);

        runner.SignalAlone(ProcFs.SigKill);
        await runner.Exited(deadline.Token);
        Assert.Single(Directory.GetFiles(ground.Ledgers));
        var reap = await ground.Run("reap");

        Assert.True(reap.Exit == 0, reap.ToString());
        AssertEnded(pids);
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    // A member still forking as the tier exits: a child it forks while the group is killed holds the output pipe, and
    // the run with it, unless the kill reaches that one too.
    [UnixFact]
    public async Task A_member_forking_as_the_tier_exits_ends_with_the_tier()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", "i=0; while [ $i -lt 1000 ]; do sleep 1000 & i=$((i+1)); done &\n");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        using var ps = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ps", ["-axo", "pgid=,stat="]) { RedirectStandardOutput = true })!;
        var groups = (await ps.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain(groups, g => g[0] == $"{ground.Pid("unit")}" && g[1][0] != 'Z');
    }

    // git's objects are read-only, and Windows deletes no such file.
    [Fact]
    public async Task A_run_s_directory_goes_with_the_read_only_files_in_it()
    {
        using var ground = Ground("go");
        var made = Directory.CreateDirectory(Path.Combine(ground.Root, "made", "objects")).FullName;
        File.WriteAllText(Path.Combine(made, "object"), "");
        File.SetAttributes(Path.Combine(made, "object"), FileAttributes.ReadOnly);
        var record = new LedgerRecord("01readonly", new LedgerRunner(1, 0), ground.Repo, [new LedgerDirectory(Path.GetDirectoryName(made)!)]);

        Assert.Empty(await LedgerTeardown.TearDownAsync(record, []));

        Assert.False(Directory.Exists(Path.GetDirectoryName(made)));
    }

    private static RunnerGround Ground(string how)
    {
        var ground = RunnerGround.Create($"tier \"leaves\" {{\n  run \"python3\" \"leaves.py\" \"{how}\"\n  reports \"none\"\n}}\n");
        ground.Write("leaves.py", Leaves);
        return ground;
    }

    private static async Task<int[]> Pids(RunnerGround ground, Task? run, CancellationToken ct)
    {
        while (!ground.Exists("pids"))
        {
            Assert.False(run is null or { IsCompleted: true }, "the run ended before its tier had started its processes");
            await Task.Delay(20, ct);
        }
        return [.. ground.Read("pids").Split(' ').Select(int.Parse)];
    }

    private static void AssertEnded(int[] pids)
    {
        string[] names = ["the tier's process", "its child", "the orphan"];
        Assert.Equal(names.Length, pids.Length);
        var left = names.Zip(pids).Where(p => !RunnerGround.Ended(p.Second)).Select(p => $"{p.First} {p.Second}").ToArray();
        try
        {
            Assert.True(left.Length == 0, $"still running: {string.Join(", ", left)}");
        }
        finally
        {
            foreach (var (_, pid) in names.Zip(pids).Where(p => left.Contains($"{p.First} {p.Second}")))
                System.Diagnostics.Process.GetProcessById(pid).Kill();
        }
    }
}
