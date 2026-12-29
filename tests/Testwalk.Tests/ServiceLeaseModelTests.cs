using System.Text.Json;

namespace Testwalk.Tests;

/// <summary>
/// models/service-lease.kdl, the shared test services and the runs that use them, holds its invariants; without the count of the
/// other users the check finds the fault; and every scenario passes through the real ServiceLease (models/ServiceLeaseDriver).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class ServiceLeaseModelTests
{
    private static string Model => RepoFiles.FullPath("models/service-lease.kdl");

    [Fact]
    public async Task The_model_holds_its_invariants_with_no_deadlock()
    {
        using var temp = new TempDir();

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["check", Model, "--out", temp.Path, "--json"]);

        Assert.True(exit == 0, $"{stdout}\n{stderr}");
        Assert.True(JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("ok").GetBoolean(), stdout);
    }

    [Theory]
    // The user count: the first run to end stops the service under the other.
    [InlineData("service is ByRun and count(Run, Uses, Unwatched, InGrace) == 1", "service is ByRun", "a-used-service-runs")]
    // A run whose watcher was killed counts for as long as it runs.
    [InlineData("service is ByRun and count(Run, Uses, Unwatched, InGrace) == 1", "service is ByRun and count(Run, Uses, InGrace) == 1", "a-used-service-runs")]
    // The last run's stop.
    [InlineData("move from=\"InGrace\" to=\"Gone\" {\n            effect machine=\"Service\" from=\"ByRun\" to=\"Stopped\"\n        }", "move from=\"InGrace\" to=\"Gone\"", "nothing-stays-up-for-nobody")]
    public async Task Without_a_rule_the_check_finds_the_fault(string rule, string without, string invariant)
    {
        var text = await File.ReadAllTextAsync(Model);
        Assert.Equal(2, text.Split(rule).Length);
        using var temp = new TempDir();
        var broken = Path.Combine(temp.Path, "service-lease.kdl");
        await File.WriteAllTextAsync(broken, text.Replace(rule, without, StringComparison.Ordinal));

        var (exit, stdout, _) = await ModelRun.Statewalk(["check", broken, "--out", Path.Combine(temp.Path, "out"), "--json"]);

        Assert.True(exit != 0, stdout);
        Assert.Contains(invariant, ModelRun.Violated(stdout));
    }

    [Fact]
    public async Task Every_generated_scenario_passes_through_the_real_lease()
    {
        using var temp = new TempDir();
        var features = Path.Combine(temp.Path, "features");
        var (genExit, genOut, genErr) = await ModelRun.Statewalk(["gen", Model, "--out", features]);
        Assert.True(genExit == 0, $"{genOut}\n{genErr}");
        // A lease refuses nothing: when a run starts or is killed is not its to say, so the driver would answer these itself.
        File.Delete(Path.Combine(features, "refusals.feature"));

        var (exit, stdout, stderr) = await ModelRun.Statewalk(["run", Model, features, "--driver", $"dotnet {ModelRun.Driver("ServiceLeaseDriver")}", "--jobs", "4", "--json"]);

        var scenarios = JsonDocument.Parse(ModelRun.Json(stdout)).RootElement.GetProperty("scenarios").EnumerateArray().ToArray();
        var failed = scenarios.Where(s => s.GetProperty("outcome").GetString() != "pass").Select(s => s.GetRawText()).ToArray();
        Assert.True(failed.Length == 0, $"{failed.Length} of {scenarios.Length} did not pass:\n{string.Join("\n", failed.Take(4))}\n{stderr}");
        Assert.True(scenarios.Length > 10, $"only {scenarios.Length} scenarios");
        Assert.True(exit == 0, $"{stdout}\n{stderr}");
    }
}
