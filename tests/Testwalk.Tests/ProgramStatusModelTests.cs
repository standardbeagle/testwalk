using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/program-status.kdl, what the terminal shows of a run, holds its invariant; when a tick may write after the end the
/// check finds the fault; and every scenario passes through the real ProgramStatus (models/ProgramStatusDriver).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class ProgramStatusModelTests
{
    private static string Model => RepoFiles.FullPath("models/program-status.kdl");

    [Fact]
    public async Task The_model_holds_its_invariant_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Theory]
    [InlineData("move from=\"Result\" to=\"Result\"", "move from=\"Result\" to=\"BackToWork\"")]
    [InlineData("move from=\"Silent\" to=\"Silent\"", "move from=\"Silent\" to=\"BackToWork\"")]
    public async Task A_tick_that_does_not_ask_whether_the_run_is_over_is_found(string rule, string without)
    {
        var text = await File.ReadAllTextAsync(Model);
        Assert.Equal(2, text.Split(rule).Length);
        using var temp = new TempDir();
        var broken = Path.Combine(temp.Path, "program-status.kdl");
        await File.WriteAllTextAsync(broken, text.Replace(rule, without, StringComparison.Ordinal));

        var (exit, stdout, _) = await ModelRun.Statewalk(["check", broken, "--out", Path.Combine(temp.Path, "out"), "--json"]);

        Assert.True(exit != 0, stdout);
        Assert.Contains("the-end-is-the-end", ModelRun.Violated(stdout));
    }

    [Fact]
    public async Task Every_generated_scenario_passes_through_the_real_class()
    {
        using var temp = new TempDir();
        var features = Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await ModelRun.Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["run", Model, features, "--driver", $"dotnet {ModelRun.Driver("ProgramStatusDriver")}", "--json"]);

        var scenarios = JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length >= 5, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }
}
