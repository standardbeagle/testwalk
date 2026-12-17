using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>What BeagleTerm's adoption of testwalk 0.2.0 found, through the built tool on samples/models.</summary>
[Trait("Tier", "Integration")]
public sealed class BeagleTermGapsTests
{
    private const string Plan = """
        tier "models" {
          statewalk "run" "lamp.kdl" "features" "--driver" "python3 driver.py"
          statewalk "check" "lamp.kdl"
        }
        """;

    // B: the finding said only "... failed"; the expected/observed table and the path had to be got by hand.
    [Fact]
    public async Task A_failed_scenario_carries_its_expected_observed_table_and_path_into_the_finding_and_the_event()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", Plan);

        var run = await sample.RunAsync([], new() { ["LAMP_BUG"] = "stuck" });

        Assert.True(run.Exit == 1, run.ToString());
        var finding = run.Result.GetProperty("findings").EnumerateArray().First().GetProperty("message").GetString()!;
        Assert.Contains("l1 expected Off, observed On", finding);
        Assert.Contains("path: ", finding);
        Assert.Contains("instance | expected | observed", finding);
        var failed = run.Of("fail")[0].GetProperty("message").GetString()!;
        Assert.Contains("instance | expected | observed", failed);
        Assert.Contains("l1 | Off | On", failed);
    }

    // C: one driver fault ended the tier; the rest never ran and nothing said so.
    [Fact]
    public async Task A_driver_fault_runs_the_rest_and_lists_what_did_not_run()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", Plan);

        var run = await sample.RunAsync([], new() { ["LAMP_BUG"] = "fault" });

        Assert.Equal(CheckExitCodes.Unreadable, run.Exit);
        Assert.Contains(run.Lines, l => l.Contains("statewalk check lamp.kdl: 1 passed"));
        Assert.Contains(run.Lines, l => l.Contains("NOT RUN models run lamp.kdl > ") && l.Contains("the driver lost its connection"));
        Assert.Contains(run.Lines, l => l.Contains("statewalk run lamp.kdl: ") && l.Contains("not run"));
        Assert.Contains("did not run", run.Result.GetProperty("reason").GetString());
    }

    // D: statewalk's coverage was never kept.
    [Fact]
    public async Task A_run_node_keeps_statewalk_s_coverage_beside_the_tier_s_reports()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", Plan);
        var reports = Path.Combine(sample.Home, "caller-reports");
        Directory.CreateDirectory(reports);

        var run = await sample.RunAsync([], new() { [TestRun.ReportsVariable] = reports });

        Assert.True(run.Exit == 0, run.ToString());
        var coverage = Directory.EnumerateFiles(reports, "*statewalk-coverage-*.json", SearchOption.AllDirectories).Single();
        Assert.Contains("\"transitions\"", File.ReadAllText(coverage));
    }
}

[Trait("Tier", "Unit")]
public sealed class BuildFaultTests
{
    [Theory]
    [InlineData("Program.cs(3,1): error CS1002: ; expected", null)]
    [InlineData("src/a.ts(1,5): error TS2322: Type 'x' is not assignable", null)]
    [InlineData("error[E0308]: mismatched types\nBlocking waiting for file lock on build directory", null)]
    [InlineData("    Blocking waiting for file lock on package cache", "Blocking waiting for file lock on package cache")]
    [InlineData("error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.", "NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.")]
    [InlineData("fatal: unable to access 'https://github.com/x/': Could not resolve host: github.com", "Could not resolve host: github.com")]
    [InlineData("step 2\ntestwalk-host-fault: the shared cache was mid-rebuild\n", "the shared cache was mid-rebuild")]
    [InlineData("make: *** [all] Error 2", null)]
    public void A_build_failure_is_the_host_s_only_when_its_output_says_so(string printed, string? fault) =>
        Assert.Equal(fault, Testwalk.Engine.BuildFault.HostFault(printed));
}
