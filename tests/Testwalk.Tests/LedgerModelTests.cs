using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/ledger.kdl, the ledger of a run whose Keycloak may stop answering, holds its invariants; without any one of its
/// rules the check finds the fault; and every scenario passes through the real ledger, teardown and reap (models/LedgerDriver).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class LedgerModelTests
{
    private const string Unanswered = "effect machine=\"Verdict\" from=\"Owed\" to=\"Given\"  // no answer is a survivor, not an exception";

    private static string Model => RepoFiles.FullPath("models/ledger.kdl");

    [Fact]
    public async Task The_model_holds_its_invariants_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Theory]
    // The service's silence goes through as an exception: the process ends and nobody has the verdict.
    [InlineData(Unanswered, "", "a-run-ends-with-its-verdict")]
    // The ledger is deleted though the service never said the realm is gone: no reap finds it.
    [InlineData(Unanswered, "effect machine=\"Verdict\" from=\"Owed\" to=\"Given\"\n            effect machine=\"Ledger\" from=\"Names\" to=\"Cleared\"",
        "a-realm-left-is-named")]
    public async Task Without_a_rule_the_check_finds_the_fault(string rule, string without, string invariant)
    {
        var text = await File.ReadAllTextAsync(Model);
        Assert.Equal(2, text.Split(rule).Length);
        using var temp = new TempDir();
        var broken = Path.Combine(temp.Path, "ledger.kdl");
        await File.WriteAllTextAsync(broken, text.Replace(rule, without, StringComparison.Ordinal));

        var (exit, stdout, _) = await ModelRun.Statewalk(["check", broken, "--out", Path.Combine(temp.Path, "out"), "--json"]);

        Assert.True(exit != 0, stdout);
        Assert.Contains(invariant, ModelRun.Violated(stdout));
    }

    [Fact]
    public async Task Every_generated_scenario_passes_through_the_real_ledger()
    {
        using var temp = new TempDir();
        var features = Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await ModelRun.Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["run", Model, features, "--driver", $"dotnet {ModelRun.Driver("LedgerDriver")}", "--json"]);

        var scenarios = JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length > 5, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }
}
