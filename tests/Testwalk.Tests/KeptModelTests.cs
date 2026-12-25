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

    [Theory]
    // The lock: a second run may take the notes of one that is going on.
    [InlineData("(a is CutA or a is DoneA) and tree is Same and notes is Some", "tree is Same and notes is Some", "one-has-the-notes")]
    // The key: the notes are found whatever the tree is now.
    [InlineData("(a is CutA or a is DoneA) and tree is Same and notes is Some", "(a is CutA or a is DoneA) and notes is Some", "never-for-another-tree")]
    // Reading the tree again before a line is written.
    [InlineData("action \"settle\" {\n        move from=\"Waiting\" to=\"Written\" {\n            effect machine=\"Notes\" from=\"Empty\" to=\"Some\"\n        }\n        requires \"a is RunsA and tree is Same\"",
        "action \"settle\" {\n        move from=\"Waiting\" to=\"Written\" {\n            effect machine=\"Notes\" from=\"Empty\" to=\"Some\"\n        }\n        requires \"a is RunsA\"", "used-only-when-proved")]
    // The strike: a pass that did not stand stays in the file.
    [InlineData("move from=\"Written\" to=\"Refuted\" {\n            effect machine=\"Notes\" from=\"Some\" to=\"Empty\"\n        }", "move from=\"Written\" to=\"Refuted\"", "used-only-when-proved")]
    public async Task Without_a_rule_the_check_finds_the_fault(string rule, string without, string invariant)
    {
        var text = await File.ReadAllTextAsync(Model);
        Assert.Equal(2, text.Split(rule).Length);
        using var temp = new TempDir();
        var broken = Path.Combine(temp.Path, "kept.kdl");
        await File.WriteAllTextAsync(broken, text.Replace(rule, without, StringComparison.Ordinal));

        var (exit, stdout, _) = await ModelRun.Statewalk(["check", broken, "--out", Path.Combine(temp.Path, "out"), "--json"]);

        Assert.True(exit != 0, stdout);
        Assert.Contains(invariant, ModelRun.Violated(stdout));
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
