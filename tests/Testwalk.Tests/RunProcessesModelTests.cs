using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/run-processes.kdl, what becomes of a run's processes when it ends, is torn down or is killed, holds its invariants; without any one of its rules the check
/// finds the fault; and every scenario passes with real processes (models/RunProcessesDriver).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class RunProcessesModelTests
{
    private static string Model => RepoFiles.FullPath("models/run-processes.kdl");

    [Fact]
    public async Task The_model_holds_its_invariants_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Theory]
    // The command begins before the ledger names it.
    [InlineData("            effect machine=\"Ledger\" from=\"Open\" to=\"Names\"\n", "", "what-runs-is-named")]
    // The teardown ends the step's group and nothing that left it.
    [InlineData("            effect machine=\"Orphan\" from=\"Runs\" to=\"Ended\"\n            effect machine=\"Ledger\" from=\"Open\"", "            effect machine=\"Ledger\" from=\"Open\"", "a-run-that-is-over-left-nothing")]
    // So does the reap of a killed run.
    [InlineData("            effect machine=\"Orphan\" from=\"Runs\" to=\"Ended\"\n        }\n        requires \"runner is Killed\"", "        }\n        requires \"runner is Killed\"", "what-runs-is-named")]
    // A held command goes on waiting for a runner that is gone.
    [InlineData("            effect machine=\"Step\" from=\"Held\" to=\"Ended\"\n", "", "nothing-is-held-for-a-dead-runner")]
    public async Task Without_a_rule_the_check_finds_the_fault(string rule, string without, string invariant)
    {
        var text = await File.ReadAllTextAsync(Model);
        Assert.Contains(rule, text);
        using var temp = new TempDir();
        var broken = Path.Combine(temp.Path, "run-processes.kdl");
        await File.WriteAllTextAsync(broken, text.Replace(rule, without, StringComparison.Ordinal));

        var (exit, stdout, _) = await ModelRun.Statewalk(["check", broken, "--out", Path.Combine(temp.Path, "out"), "--json"]);

        Assert.True(exit != 0, stdout);
        Assert.Contains(invariant, ModelRun.Violated(stdout));
    }

    [Fact]
    public async Task Every_generated_scenario_passes_with_real_processes()
    {
        using var temp = new TempDir();
        var features = Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await ModelRun.Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["run", Model, features, "--driver", $"dotnet {ModelRun.Driver("RunProcessesDriver")}", "--json"]);

        var scenarios = JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length > 5, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }
}
