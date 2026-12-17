using Microsoft.Extensions.Time.Testing;
using Testwalk.Reports;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>The scan over a whole run: a tier that prints a held secret, writes it into its reports and into tman's log.</summary>
[Trait("Tier", "Integration")]
public sealed class CredentialScanRunTests
{
    private const string Value = "admin-0123456789abcdef";

    [Fact]
    public async Task A_secret_in_a_tier_s_output_reports_or_tman_log_fails_the_run_naming_each_place_never_the_value()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", $"""
            echo "token {Value}"
            echo "{Value}" > "$reports/attachment.txt"
            mkdir -p .tman && echo "{Value}" > .tman/app.log
            exit 1
            """);
        var plan = TestPlanFile.Read(ground.Read(TestPlan.FileName));
        var lines = new StringWriter();

        var result = await new TestRunner(new FakeTimeProvider(), lines, ScriptedPressure.Idle).RunAsync(
            new TestRunRequest(plan, plan.Tiers, [], ground.Repo, ground.Ledgers, ground.Caller, [new RunSecret("admin.password", Value)]),
            CancellationToken.None);

        var fail = Assert.IsType<CheckResult.Fail>(result);
        Assert.Equal(
            [
                "failed with no failed test in its reports, exit 1: token <admin.password>",
                "the output of tier 'unit' holds the secret admin.password",
                "attachment.txt in tier 'unit''s reports holds the secret admin.password",
                ".tman/app.log holds the secret admin.password",
            ],
            fail.Findings.Select(f => f.Message));
        Assert.DoesNotContain(Value, CheckCli.Render("test", result) + lines + File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile)));
    }

    // A re-measure replaces the first measure's numbers, never its reports' place in the scan.
    [Fact]
    public async Task A_secret_in_the_reports_of_a_re_measured_tier_s_first_measure_fails_the_run()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  budget \"5s\"\n"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", $"""
            if [ ! -f measured-once ]; then : > measured-once; echo "{Value}" > "$reports/attachment.txt"; fi
            """);
        var plan = TestPlanFile.Read(ground.Read(TestPlan.FileName));

        var result = await new TestRunner(new ScriptedClock(TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.Zero, TimeSpan.FromSeconds(1)), new StringWriter(), ScriptedPressure.Idle)
            .RunAsync(new TestRunRequest(plan, plan.Tiers, [], ground.Repo, ground.Ledgers, ground.Caller, [new RunSecret("admin.password", Value)]),
                CancellationToken.None);

        Assert.Equal("attachment.txt in tier 'unit''s first measure's reports holds the secret admin.password",
            Assert.Single(Assert.IsType<CheckResult.Fail>(result).Findings).Message);
    }

    // `./test` runs the runner under tman, which holds .tman/<alias>.lock exclusively for as long as
    // the runner lives (every ./test once died reading .tman/test.lock).
    [Fact]
    public async Task The_lock_tman_holds_while_the_run_lives_is_not_read_and_its_log_still_is()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", $"""
            echo "{Value}" > .tman/test.log
            exit 0
            """);
        Directory.CreateDirectory(Path.Combine(ground.Repo, ".tman"));
        using var held = new FileStream(Path.Combine(ground.Repo, ".tman", "test.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var plan = TestPlanFile.Read(ground.Read(TestPlan.FileName));

        var result = await new TestRunner(new FakeTimeProvider(), new StringWriter(), ScriptedPressure.Idle).RunAsync(
            new TestRunRequest(plan, plan.Tiers, [], ground.Repo, ground.Ledgers, ground.Caller, [new RunSecret("admin.password", Value)]),
            CancellationToken.None);

        Assert.Equal(".tman/test.log holds the secret admin.password", Assert.Single(Assert.IsType<CheckResult.Fail>(result).Findings).Message);
    }
}
