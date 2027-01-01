using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/batches.kdl, the batch lifecycle, holds its invariants, and every scenario statewalk generates from it
/// passes through the real BatchQueue (models/BatchesDriver, built with the solution). Needs statewalk on PATH.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class BatchesModelTests
{
    private static string Model => RepoFiles.FullPath("models/batches.kdl");

    [Fact]
    public async Task The_model_holds_its_invariants_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Fact]
    public async Task Every_variant_breaks_the_rule_it_names()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--variants", "--out", temp.Path]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.Contains("booked-by-slots-alone", stdout);
        Assert.Contains("a-batch-passes-a-waiting-retry", stdout);
    }

    [Theory]
    // Work given back for its room is counted as a void: a few requests would stop the box.
    [InlineData("move from=\"In1\" to=\"Queued\" {", "move from=\"In1\" to=\"Queued\" {\n            effect machine=\"Box\" from=\"Open\" to=\"OneVoid\"", "a-void-was-a-void")]
    // Work given back is dropped: tests nobody ran, in a run that looks whole.
    [InlineData("move from=\"In1\" to=\"Queued\" {", "move from=\"In1\" to=\"Unrun\" {", "unrun-only-when-drained")]
    public async Task Without_a_rule_the_check_finds_the_fault(string rule, string without, string invariant)
    {
        var text = await File.ReadAllTextAsync(Model);
        Assert.Equal(2, text.Split(rule).Length);
        using var temp = new TempDir();
        var broken = System.IO.Path.Combine(temp.Path, "batches.kdl");
        await File.WriteAllTextAsync(broken, text.Replace(rule, without, StringComparison.Ordinal));

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", broken, "--out", System.IO.Path.Combine(temp.Path, "out"), "--json"]);

        Assert.True(exit != 0, stdout);
        Assert.True(ModelRun.Violated(stdout).Contains(invariant), $"{stdout}\n{stderr}");
    }

    [Fact]
    public async Task Every_generated_scenario_passes_through_the_real_queue()
    {
        using var temp = new TempDir();
        var features = System.IO.Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await ModelRun.Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["run", Model, features, "--driver", $"dotnet {ModelRun.Driver("BatchesDriver")}", "--json"]);

        var scenarios = JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length > 20, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }
}
