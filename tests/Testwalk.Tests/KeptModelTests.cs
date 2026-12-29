using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/kept.kdl, the notes a run keeps of what passed, holds its invariants; without any one of its rules the check
/// finds the fault; and every scenario passes through the real KeptResults (models/KeptDriver).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class KeptModelTests
{
    private static string Model => RepoFiles.FullPath("models/kept.kdl");

    [Fact]
    public async Task The_model_holds_its_invariants_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Fact]
    public async Task Without_a_rule_the_check_finds_the_fault()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--variants", "--out", temp.Path]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        foreach (var variant in new[] { "two-holders", "found-for-any-tree", "tree-not-read-again", "failed-taken-as-proved", "lost-on-a-stop" })
            Assert.Contains(variant, stdout);
    }

    [Fact]
    public async Task Every_generated_scenario_passes_through_the_real_notes()
    {
        using var temp = new TempDir();
        var features = Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await ModelRun.Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["run", Model, features, "--driver", $"dotnet {ModelRun.Driver("KeptDriver")}", "--json"]);

        var scenarios = JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length > 10, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }
}
