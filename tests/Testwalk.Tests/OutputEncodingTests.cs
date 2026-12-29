namespace Testwalk.Tests;

/// <summary>What the built testwalk prints is UTF-8 on every system, whatever code page a console has: its result is JSON others read.</summary>
public sealed class OutputEncodingTests
{
    [Fact]
    public async Task A_result_s_characters_arrive_as_they_are()
    {
        const string script = "größe → 測試.py";
        using var ground = RunnerGround.Create($"tier \"unit\" {{\n  run \"./{script}\"\n  reports \"none\"\n}}\n");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var testwalk = WorktrackProcess.Start("testwalk", [], new Dictionary<string, string> { ["HOME"] = ground.Home }, ground.Repo);

        var exit = await testwalk.Exited(deadline.Token);

        Assert.True(exit == Reports.CheckExitCodes.Missing, testwalk.Tail());
        var result = System.Text.Json.JsonDocument.Parse(testwalk.Lines.Last(l => l.StartsWith("{\"check\"", StringComparison.Ordinal))).RootElement;
        Assert.Contains(script, result.GetProperty("reason").GetString());
    }
}
