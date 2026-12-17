using System.Runtime.InteropServices;
using System.Text.Json;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// The ledger against a runner that does not finish: the built <c>worktrack test</c> as its own
/// process, killed or stopped while a tier's process is running. Each starts the built binary (a
/// few hundred milliseconds of .NET start-up), so these are the smoke tier's, and few. The tier
/// says it is running by writing to a FIFO the test reads, so the test kills the runner at a known
/// point, never after a sleep.
/// </summary>
[Trait("Tier", "Smoke")]
public sealed class RunnerKillTests
{
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(string path, uint mode);

    // A runner SIGKILLed mid-tier cannot tear down; the next start (here `reap`, which does only
    // that) reads its ledger, sees its runner gone, and kills what it names.
    [Fact]
    public async Task A_killed_runner_s_tier_is_reaped_by_the_next_run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var ground = RunningTier();
        await using var runner = StartRunner(ground);
        var tier = await UntilTierRuns(ground, runner, deadline.Token);

        runner.SignalAlone(ProcFs.SigKill);
        await runner.Exited(deadline.Token);

        Assert.False(RunnerGround.Ended(tier), "the kill took the tier with the runner; nothing is left to reap");
        Assert.Single(Directory.GetFiles(ground.Ledgers));

        var reap = await ground.Run("reap");

        Assert.True(reap.Exit == 0, reap.ToString());
        Assert.Contains("whose runner is gone", reap.Stderr);
        Assert.True(RunnerGround.Ended(tier), $"the tier {tier} outlived the reap");
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
        Assert.False(Directory.Exists(RunDirectory(ground)), "the reap left the dead run's directory");
    }

    [Fact]
    public async Task A_stopped_runner_tears_down_before_it_exits()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var ground = RunningTier();
        await using var runner = StartRunner(ground);
        var tier = await UntilTierRuns(ground, runner, deadline.Token);

        runner.SignalAlone(ProcFs.SigTerm);
        var exit = await runner.Exited(deadline.Token);

        Assert.True(exit == CheckExitCodes.Unreadable, runner.Tail());
        Assert.True(RunnerGround.Ended(tier), $"the tier {tier} outlived its runner's teardown");
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
        Assert.False(Directory.Exists(RunDirectory(ground)), "the stopped run left its directory");
    }

    // The tier writes its report, then says it is running on the FIFO and becomes a sleep: a test
    // process the runner is waiting on.
    private static RunnerGround RunningTier()
    {
        var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        Assert.Equal(0, MakeFifo(Path.Combine(ground.Repo, "running.fifo"), Convert.ToUInt32("600", 8)));
        ground.Write("then-unit.sh", "echo running > running.fifo\nexec sleep 1000\n");
        return ground;
    }

    private static WorktrackProcess StartRunner(RunnerGround ground) =>
        WorktrackProcess.Start("runner", [],
            new Dictionary<string, string> { ["HOME"] = ground.Home, [TestRun.ReportsVariable] = ground.Caller }, ground.Repo);

    /// <summary>The tier's pid once it says it is running; fails quoting the runner if it exits first.</summary>
    private static async Task<int> UntilTierRuns(RunnerGround ground, WorktrackProcess runner, CancellationToken ct)
    {
        var fifo = Path.Combine(ground.Repo, "running.fifo");
        // Opening a FIFO to read blocks until a writer opens it, so the open runs off this thread.
        var running = Task.Run(() => File.ReadAllText(fifo), ct);
        var exited = runner.Exited(ct);
        if (await Task.WhenAny(running, exited) == exited)
        {
            // Release the blocked open so its thread is not left waiting on a writer that never comes.
            await File.WriteAllTextAsync(fifo, "", CancellationToken.None);
            Assert.Fail($"the runner exited {await exited} before its tier ran:\n{runner.Tail()}");
        }
        Assert.Equal("running\n", await running);
        return ground.Pid("unit");
    }

    private static string RunDirectory(RunnerGround ground) =>
        JsonDocument.Parse(ground.Read("ledger-unit.json")).RootElement.GetProperty("resources")[0].GetProperty("path").GetString()!;
}
