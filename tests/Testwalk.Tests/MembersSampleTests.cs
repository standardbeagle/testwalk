namespace Testwalk.Tests;

/// <summary>
/// samples/members, the sample the README, the tutorial and the demo film quote: its unit tests pass, its models
/// tier finds the restore bug, and the one-line fix the docs give makes every scenario pass.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class MembersSampleTests
{
    [Fact]
    public async Task The_restore_bug_fails_every_scenario_that_restores_someone_who_never_signed_in()
    {
        using var sample = new SampleGround("members");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.StartsWith("unit ", StringComparison.Ordinal) && l.EndsWith("ok", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.Contains("statewalk run members.kdl: 204 passed, 42 failed, 0 not checked"));
        Assert.All(run.Of("fail"), e => Assert.Contains("expected Invited, observed Active", e.GetProperty("message").GetString()));
        Assert.Contains(run.Of("fail"), e => e.GetProperty("message").GetString()!
            .Contains("path: invite on jeff as sally → remove on jeff as sally → restore on jeff as sally"));
    }

    [Fact]
    public async Task The_documented_one_line_fix_makes_every_scenario_pass()
    {
        using var sample = new SampleGround("members");
        var app = File.ReadAllText(Path.Combine(sample.Repo, "app.py"));
        const string bug = "            # A restored member gets their seat back.\n            m[\"status\"] = \"active\"\n";
        Assert.Contains(bug, app);
        sample.Write("app.py", app.Replace(bug, "            m[\"status\"] = \"active\" if m[\"signed_in\"] else \"invited\"\n"));

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk run members.kdl: 246 passed, 0 failed, 0 not checked"));
    }

    [Fact]
    public async Task The_committed_diagram_is_the_one_the_model_draws()
    {
        using var sample = new SampleGround("members");
        var committed = File.ReadAllText(Path.Combine(sample.Repo, "members.mmd"));
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"check\" \"members.kdl\" \"--out\" \"drawn\"\n}\n" + SampleGround.DrivenElsewhere("members.kdl"));

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal(File.ReadAllText(Path.Combine(sample.Repo, "drawn", "members.mmd")), committed);
    }
}
