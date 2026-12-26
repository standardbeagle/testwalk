using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/giveway.kdl, what becomes of a model's commands when their room is taken, holds its invariants; without any one of its rules the check
/// finds the fault; and every scenario passes through the real ModelsTier (models/GiveWayDriver).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class GiveWayModelTests
{
    private static string Model => RepoFiles.FullPath("models/giveway.kdl");

    [Fact]
    public async Task The_model_holds_its_invariants_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Theory]
    // The kill gives the command an exit, and that is taken for its answer.
    [InlineData("effect machine=\"Plain\" from=\"Runs\" to=\"Stopped\"", "effect machine=\"Plain\" from=\"Runs\" to=\"Ended\"", "only-its-own-end-counts")]
    // The command goes on though its room was asked for at once.
    [InlineData("            effect machine=\"Plain\" from=\"Runs\" to=\"Stopped\"\n", "", "no-room-holds-no-plain-command")]
    // The command that runs a container is ended too: the container goes on, and nobody waits for it.
    [InlineData("effect machine=\"Plain\" from=\"Runs\" to=\"Stopped\"", "effect machine=\"Plain\" from=\"Runs\" to=\"Stopped\"\n            effect machine=\"Container\" from=\"Runs\" to=\"Waits\"", "a-container-has-its-command")]
    public async Task Without_a_rule_the_check_finds_the_fault(string rule, string without, string invariant)
    {
        var text = await File.ReadAllTextAsync(Model);
        Assert.Contains(rule, text);
        using var temp = new TempDir();
        var broken = Path.Combine(temp.Path, "giveway.kdl");
        await File.WriteAllTextAsync(broken, text.Replace(rule, without, StringComparison.Ordinal));

        var (exit, stdout, _) = await ModelRun.Statewalk(["check", broken, "--out", Path.Combine(temp.Path, "out"), "--json"]);

        Assert.True(exit != 0, stdout);
        Assert.Contains(invariant, ModelRun.Violated(stdout));
    }

    [Fact]
    public async Task Every_generated_scenario_passes_through_the_real_tier()
    {
        using var temp = new TempDir();
        var features = Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await ModelRun.Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["run", Model, features, "--driver", $"dotnet {ModelRun.Driver("GiveWayDriver")}", "--json"]);

        var scenarios = JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length > 5, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }
}
