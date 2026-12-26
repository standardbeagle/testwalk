using Testwalk.Engine;
using Testwalk.Runs;

namespace Testwalk.Tests;

/// <summary>A command that is stopped in the middle: its caller hears of the cancel, never of the exit the kill gave it.</summary>
[Trait("Tier", "Integration")]
public sealed class CancelledCommandTests
{
    // The kill lands before the cancel is seen; many at once, so that now and then the exit is noticed in between.
    [Fact]
    public async Task A_command_killed_by_a_cancel_never_ends_as_if_by_itself()
    {
        using var temp = new TempDir();
        var setsid = ProgramPath.Resolve("setsid", temp.Path, Environment.GetEnvironmentVariable("PATH"))!;
        var processes = new LedgeredProcesses(RunLedger.Open(System.IO.Path.Combine(temp.Path, "ledger"), "cancelled", temp.Path), setsid, temp.Path,
            new CredentialScan(new RunValues([])), temp.Path);
        var ended = new System.Collections.Concurrent.ConcurrentBag<int>();

        await Parallel.ForEachAsync(Enumerable.Range(0, 400), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) =>
        {
            using var cancel = new CancellationTokenSource();
            var run = processes.RunAsync("nap", ["sleep", "60"], new Dictionary<string, string>(), cancel.Token);
            await Task.Delay(5 + i % 40, CancellationToken.None);
            await cancel.CancelAsync();
            try { ended.Add((await run).ExitCode); }
            catch (OperationCanceledException) { }
        });

        Assert.Empty(ended);
    }
}
