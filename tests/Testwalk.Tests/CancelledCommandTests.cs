using Testwalk.Engine;
using Testwalk.Runs;

namespace Testwalk.Tests;

/// <summary>A command that is stopped in the middle: its caller hears of the cancel, never of the exit the kill gave it.</summary>
[Trait("Tier", "Integration")]
public sealed class CancelledCommandTests
{
    // The kill lands before the cancel is told; held there, the command's exit is always seen first.
    [Fact]
    public async Task A_command_killed_by_a_cancel_never_ends_as_if_by_itself()
    {
        using var temp = new TempDir();
        var setsid = ProgramPath.Resolve("setsid", temp.Path, Environment.GetEnvironmentVariable("PATH"))!;
        var held = false;
        var processes = new LedgeredProcesses(RunLedger.Open(System.IO.Path.Combine(temp.Path, "ledger"), "cancelled", temp.Path), setsid, temp.Path,
            new CredentialScan(new RunValues([])), temp.Path)
        {
            Killed = () =>
            {
                held = true;
                Thread.Sleep(TimeSpan.FromSeconds(1));
            },
        };
        using var cancel = new CancellationTokenSource();
        var run = processes.RunAsync("nap", ["sleep", "60"], new Dictionary<string, string>(), cancel.Token);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(held);
    }
}
