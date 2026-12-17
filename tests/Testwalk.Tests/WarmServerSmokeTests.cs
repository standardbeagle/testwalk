using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>The warm server under the built <c>worktrack</c> binary, killed while the server is up.</summary>
[Trait("Tier", "Smoke")]
public sealed class WarmServerSmokeTests
{
    // A runner SIGKILLed while its server is up cannot stop it; the next start reaps it from the ledger.
    [Fact]
    public async Task A_killed_runner_s_server_is_reaped_by_the_next_run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var ground = WarmServerTests.Ground("ok", RunnerGround.Tier("api", WarmServerTests.NeedsServe));
        ground.Cases("api", "a passed 0.01");
        Assert.Equal(0, WarmServerTests.MakeFifo(Path.Combine(ground.Repo, "running.fifo"), Convert.ToUInt32("600", 8)));
        ground.Write("then-api.sh", "echo running > running.fifo\nexec sleep 1000\n");
        await using var runner = WorktrackProcess.Start("runner", [],
            new Dictionary<string, string> { ["HOME"] = ground.Home, [TestRun.ReportsVariable] = ground.Caller }, ground.Repo);

        var running = Task.Run(() => File.ReadAllText(Path.Combine(ground.Repo, "running.fifo")), deadline.Token);
        var exited = runner.Exited(deadline.Token);
        if (await Task.WhenAny(running, exited) == exited)
        {
            await File.WriteAllTextAsync(Path.Combine(ground.Repo, "running.fifo"), "", CancellationToken.None);
            Assert.Fail($"the runner exited {await exited} before its tier ran:\n{runner.Tail()}");
        }
        runner.SignalAlone(ProcFs.SigKill);
        await runner.Exited(deadline.Token);
        var server = WarmServerTests.ServerPid(ground);
        Assert.False(RunnerGround.Ended(server), "the kill took the server with the runner; nothing is left to reap");

        var reap = await ground.Run("reap");

        Assert.True(reap.Exit == 0, reap.ToString());
        Assert.True(RunnerGround.Ended(server), $"the server {server} outlived the reap");
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }
}
