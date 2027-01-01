using System.Text.Json;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Engine;
using Testwalk.Config;

namespace Testwalk.Tests;

/// <summary>
/// <c>worktrack test</c> end to end in this process: a real plan file, real processes started
/// through the ledger, a fake test runner writing real JUnit reports.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class TestCommandTests
{
    // Every call to the clock moves it on by the step, so each build and tier takes exactly one step.
    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, step.Ticks);
    }

    [Fact]
    public async Task A_passing_run_writes_its_summary_and_hands_each_tier_s_reports_to_the_caller()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit") + RunnerGround.Tier("integration"));
        ground.Cases("unit", "a passed 0.01", "b passed 0.01", "c skipped 0");
        ground.Cases("integration", "d passed 0.1");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal("pass", output.Result);
        Assert.Equal("test", output.Json.GetProperty("check").GetString());
        Assert.Contains("unit  2 tests  0.02 s  100/s  wall 0.00 s  ok", output.Stderr);
        Assert.Matches("run [0-9a-z]{26}  2 tiers  wall 0.00 s  ok", output.Stderr);
        Assert.Equal(["integration-results.xml", "summary.json", "unit-results.xml"],
            Directory.GetFiles(ground.Caller).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(3, TestRun.TestsRun(TestReport.Junit, ground.Caller));

        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, "summary.json"))).RootElement;
        Assert.Equal("ok", summary.GetProperty("result").GetString());
        var unit = summary.GetProperty("tiers")[0];
        Assert.Equal("unit", unit.GetProperty("name").GetString());
        Assert.Equal(2, unit.GetProperty("tests").GetInt32());
        Assert.Equal(1, unit.GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task A_trx_tier_s_tests_reach_the_caller_as_junit_named_as_the_trx_names_them()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("web")
            + "tier \"api\" {\n  run \"sh\" \"trx.sh\" \"{reports}\"\n  reports \"trx\"\n}\n");
        ground.Cases("web", "a passed 0.01");
        ground.Write("trx.sh", """
            cat > "$1/run.trx" <<'TRX'
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
            <UnitTestResult testName="Api.Tests.Creates" outcome="Passed" duration="00:00:00.0200000"/>
            <UnitTestResult testName="Api.Tests.Later" outcome="NotExecuted" duration="00:00:00"/>
            </Results><ResultSummary outcome="Completed"><Counters total="2" executed="1" passed="1"/></ResultSummary></TestRun>
            TRX
            """);

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(2, TestRun.TestsRun(TestReport.Junit, ground.Caller));
        var api = TestReports.Read(TestReport.Junit, ground.Caller).Where(t => t.File == $"api-{TestRunner.TrxAsJunitFile}").ToArray();
        Assert.Equal([("Api.Tests.Creates", TestOutcome.Passed), ("Api.Tests.Later", TestOutcome.Skipped)], api.Select(t => (t.Name, t.Outcome)));
        Assert.Equal(TimeSpan.FromMilliseconds(20), api[0].Duration);
    }

    [Fact]
    public async Task A_failed_test_fails_the_run_names_the_test_and_ends_the_tiers()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  select \"{select}\"\n") + RunnerGround.Tier("integration"));
        ground.Cases("unit", "a passed 0.01", "broken failed 0.01");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal(["c.broken failed: no"], output.Messages());
        Assert.Equal("testwalk --tier unit --select c.broken", output.Json.GetProperty("findings")[0].GetProperty("fix").GetString());
        Assert.False(ground.Exists("argv-integration.txt"), "a tier after the failing one ran");
    }

    [Fact]
    public async Task A_tier_whose_reports_name_no_test_is_vacuous()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Vacuous, output.Exit);
        Assert.Contains("tier 'unit' exited 0 but its junit reports name no test that ran", output.Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_tier_over_its_budget_fails_the_run()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  budget \"5s\"\n"));
        ground.Cases("unit", "a passed 0.01");

        var output = await ground.Run(new SteppingClock(TimeSpan.FromSeconds(60)));

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal(["took 60.00 s, over its budget of 5s"], output.Messages());
    }

    // Measured on a laptop: the unit tier walled 4.06 s at load 3.4
    // and 9.59 s at load 10 under another checkout's build, a budget of 5s passed and failed on one sha.
    [Fact]
    public async Task A_tier_over_its_budget_once_and_within_it_on_a_re_measure_passes_naming_both_measures()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  budget \"5s\"\n"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", "echo ran >> runs-unit.txt\n");

        var output = await ground.Run(new ScriptedClock(TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.Zero, TimeSpan.FromSeconds(1)));

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(2, ground.Read("runs-unit.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("unit  1 tests  0.01 s  100/s  wall 60.00 s  budget 5s  load 1.00 (stall 0%)  fail  re-measuring", output.Stderr);
        Assert.Contains("unit  1 tests  0.01 s  100/s  wall 1.00 s  budget 5s  load 1.00 (stall 0%)  re-measured (first wall 60.00 s, load 1.00 (stall 0%))  ok", output.Stderr);
        var unit = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement.GetProperty("tiers")[0];
        Assert.Equal(1.0, unit.GetProperty("wallSeconds").GetDouble());
        var first = unit.GetProperty("firstMeasure");
        Assert.Equal(60.0, first.GetProperty("wallSeconds").GetDouble());
        Assert.Equal("took 60.00 s, over its budget of 5s", Assert.Single(first.GetProperty("findings").EnumerateArray()).GetString());
    }

    // Per-call reds at load 6 on 8 cores spent the review's rewinds on
    // the host's load. Slow twice at a load factor of 2 is the host's; at 1.11 it is the change's.
    [Theory]
    [InlineData(100, CheckExitCodes.HostBusy, "host_busy", 2.0)]
    [InlineData(20, CheckExitCodes.Fail, "fail", 1.111)]
    public async Task A_tier_slow_on_its_times_alone_twice_is_the_host_s_on_a_busy_host_and_the_change_s_on_a_quiet_one(
        int stalledSeconds, int exit, string result, double factor)
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  budget \"5s\"\n"));
        ground.Cases("unit", "a passed 0.01");
        var stall = TimeSpan.FromSeconds(stalledSeconds);

        var output = await ground.Run(new ScriptedClock(TimeSpan.Zero, TimeSpan.FromSeconds(200), TimeSpan.Zero, TimeSpan.FromSeconds(200)),
            new ScriptedPressure(TimeSpan.Zero, stall, stall, stall * 2));

        Assert.True(output.Exit == exit, output.ToString());
        Assert.Equal(result, output.Result);
        var unit = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement.GetProperty("tiers")[0];
        Assert.Equal(factor, unit.GetProperty("load").GetProperty("factor").GetDouble());
        Assert.Equal(factor, unit.GetProperty("firstMeasure").GetProperty("load").GetProperty("factor").GetDouble());
    }

    [Fact]
    public async Task A_tier_with_a_failed_test_is_not_re_measured_though_it_is_over_its_budget_too()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  budget \"5s\"\n"));
        ground.Cases("unit", "broken failed 0.01");
        ground.Write("then-unit.sh", "echo ran >> runs-unit.txt\n");

        var output = await ground.Run(new SteppingClock(TimeSpan.FromSeconds(60)));

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal(["c.broken failed: no", "took 60.00 s, over its budget of 5s"], output.Messages());
        Assert.Single(ground.Read("runs-unit.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Tiers_together_over_the_run_s_budget_fail_it_though_each_tier_is_within_its_own()
    {
        using var ground = RunnerGround.Create("budget \"1s\"\n" + RunnerGround.Tier("unit", "  budget \"20s\"\n") + RunnerGround.Tier("web", "  budget \"20s\"\n"));
        ground.Cases("unit", "a passed 0.01");
        ground.Cases("web", "b passed 0.01");

        var output = await ground.Run(new SteppingClock(TimeSpan.FromSeconds(10)));

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal(["the tiers took 20.00 s together, over the run's budget of 1s"], output.Messages());
    }

    [Fact]
    public async Task A_selection_reaches_a_tier_joined_once_with_select_join_and_repeated_per_item_without()
    {
        using var ground = RunnerGround.Create(
            RunnerGround.Tier("unit", "  select \"--filter\" \"{select}\"\n  select-join \"|\"\n")
            + RunnerGround.Tier("web", "  select \"--filter-method\" \"{select}\"\n"));
        ground.Cases("unit", "a passed 0.01");

        var output = await ground.Run("--select", "c.a", "c.b");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["--filter", "c.a|c.b"], ground.Argv("unit"));
        Assert.Equal(["--filter-method", "c.a", "--filter-method", "c.b"], ground.Argv("web"));
        Assert.Contains("selected", output.Stderr);
    }

    private const string GoTier = "  runner \"go\"\n  tests \"pay/*_test.go\"\n";

    private static RunnerGround GoGround(string before = "", string after = "")
    {
        var ground = RunnerGround.Create(before + RunnerGround.Tier("unit", GoTier) + after);
        ground.Write("pay/pay_test.go", "package pay\n\nfunc TestAdds(t *testing.T) {}\n\nfunc TestTakes(t *testing.T) {}\n");
        ground.Cases("unit", "TestAdds passed 0.01");
        return ground;
    }

    [Theory]
    [InlineData("pay/pay_test.go", "^(TestAdds|TestTakes)$")]
    [InlineData("pay", "^(TestAdds|TestTakes)$")]
    [InlineData("shop/pay.TestAdds", "^(TestAdds)$")]
    public async Task A_path_or_a_reported_name_reaches_a_tier_s_runner_as_its_filter_and_a_tier_that_owns_none_does_not_run(string item, string filter)
    {
        using var ground = GoGround(after: RunnerGround.Tier("web", "  runner \"vitest\"\n  tests \"web/**/*.test.ts\"\n"));

        var output = await ground.Run("--select", item);

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["-run", filter], ground.Argv("unit"));
        Assert.False(ground.Exists("argv-web.txt"));
        Assert.Contains("web  not run  no selected test is in it", output.Stderr);
        Assert.Empty(output.Messages("disclosed"));
    }

    [Fact]
    public async Task The_command_printed_for_a_failed_test_runs_that_test_again()
    {
        using var ground = GoGround();
        ground.Cases("unit", "TestAdds/two_(2) failed 0.01");

        var failed = await ground.Run();
        var fix = failed.Json.GetProperty("findings")[0].GetProperty("fix").GetString()!;
        Assert.Equal("testwalk --tier unit --select 'c.TestAdds/two_(2)'", fix);
        await ground.Run("--tier", "unit", "--select", fix.Split('\'')[1]);

        Assert.Equal(["-run", "^(TestAdds)$"], ground.Argv("unit"));
    }

    // The ground's host has no Postgres: a run that looked for one would end missing.
    [Fact]
    public async Task A_selection_in_a_tier_that_needs_nothing_starts_no_service_server_or_build_of_another()
    {
        const string owns = "  runner \"vitest\"\n  tests \"web/**/*.test.ts\"\n";
        using var ground = GoGround(
            WarmServerTests.Plan("ok", "") + "postgres \"18\" {\n  migrate \"sh\" \"-c\" \"echo > migrated\"\n  schema \"db\"\n  app-role \"app\"\n}\nbuild \"sh\" \"-c\" \"echo > built\"\n",
            RunnerGround.Tier("db", owns + "  needs \"postgres\"\n") + RunnerGround.Tier("api", owns + WarmServerTests.NeedsServe)
            + RunnerGround.Tier("web", owns + "  build \"sh\" \"-c\" \"echo > built-web\"\n"));
        ground.Write("serve.py", "open('served', 'w')\n");

        Assert.Equal("missing", (await ground.Run()).Result);
        var output = await ground.Run("--select", "pay/pay_test.go");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.True(ground.Exists("built"));
        Assert.Equal([false, false, false], new[] { "migrated", "served", "built-web" }.Select(ground.Exists));
    }

    [Fact]
    public async Task A_selection_no_tier_owns_builds_nothing_and_is_vacuous()
    {
        using var ground = GoGround("build \"sh\" \"-c\" \"echo > built\"\n");

        var output = await ground.Run("--select", "TestGone");

        Assert.Equal("vacuous", output.Result);
        Assert.False(ground.Exists("built"));
        Assert.False(ground.Exists("argv-unit.txt"));
    }

    // The selection's tests all live in one tier; the run is vacuous only when no tier ran one.
    [Fact]
    public async Task A_selection_that_no_tier_ran_a_test_of_is_vacuous()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit", "  select \"{select}\"\n"));

        var output = await ground.Run("--select", "c.nothing");

        Assert.Equal(CheckExitCodes.Vacuous, output.Exit);
        Assert.Contains("the selection c.nothing ran no test in any tier", output.Json.GetProperty("reason").GetString());
    }

    // Vitest given --passWithNoTests and a selection that matches none of its files exits 0 and leaves
    // its JUnit file empty (2.1.9, measured): no test ran there, and the tier after it still runs.
    [Fact]
    public async Task A_selected_tier_that_exits_0_with_an_empty_report_ran_no_test_and_the_run_goes_on()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("web", "  select \"{select}\"\n") + RunnerGround.Tier("unit", "  select \"{select}\"\n"));
        ground.Write("then-web.sh", ": > \"$reports/results.xml\"\n");
        ground.Cases("unit", "c.a passed 0.01");

        var output = await ground.Run("--select", "c.a");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(["c.a"], ground.Argv("unit"));
    }

    // A coloured diff put 0x1B into a tier's JUnit file. Cleaned, it reads,
    // and the red tier names its failed test without the escapes.
    [Fact]
    public async Task A_red_tier_whose_report_holds_terminal_escapes_fails_naming_the_test()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("web"));
        ground.Write("then-web.sh", """
            printf '<testsuites><testcase classname="c" name="\033[1mblocks the page\033[22m"><failure message="\033[31m- expected\033[39m\001"/></testcase></testsuites>' > "$reports/results.xml"
            exit 1
            """);

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal(["c.blocks the page failed: - expected"], output.Messages());
    }

    // A report not XML even cleaned leaves the tier's exit as its verdict: red, naming the tests its output names.
    [Fact]
    public async Task A_red_tier_whose_report_does_not_read_fails_on_its_exit_naming_the_tests_its_output_names()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("web"));
        ground.Write("then-web.sh", """
            printf '<testsuites><testcase' > "$reports/results.xml"
            printf '✖ blocks the page (2ms)\n✖ failing tests:\n✖ blocks the page (2ms)\n'
            exit 1
            """);

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        var messages = output.Messages();
        Assert.Equal(2, messages.Length);
        Assert.Contains("failed, and its reports could not be read", messages[0]);
        Assert.Equal("blocks the page failed (by its output)", messages[1]);
    }

    // Exit 0 with a report not XML even cleaned says nothing about whether tests ran: never a pass, and worktrack's (exit 7).
    [Fact]
    public async Task A_tier_that_exits_0_with_a_report_that_does_not_read_is_report_unreadable()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("web"));
        ground.Write("then-web.sh", "printf '<testsuites><testcase' > \"$reports/results.xml\"\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.ReportUnreadable, output.Exit);
        Assert.Equal(TestRun.ReportUnreadableResult, output.Result);
        Assert.Contains("tier 'web' exited 0 but its reports could not be read", output.Json.GetProperty("reason").GetString());
        Assert.Equal(TestRun.ReportUnreadableResult,
            JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement.GetProperty("result").GetString());
    }

    [Fact]
    public async Task Every_tier_runs_with_colour_off()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", "echo \"$NO_COLOR|$FORCE_COLOR\" > colour-unit.txt\n");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal("1|0", ground.Read("colour-unit.txt").Trim());
    }

    // An empty report and an exit that is not 0 is a runner that stopped before any test: the tier's failure, not an unreadable report.
    [Fact]
    public async Task A_tier_that_fails_with_an_empty_report_fails_naming_its_output()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("web"));
        ground.Write("then-web.sh", ": > \"$reports/results.xml\"\necho 'no config'; exit 1\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Contains("failed with no failed test in its reports", Assert.Single(output.Messages()));
    }

    [Fact]
    public async Task A_tier_that_declares_no_select_runs_whole_for_a_selection_and_the_pass_says_so()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");

        var output = await ground.Run("--select", "c.a");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.DoesNotContain(ground.Argv("unit"), a => a.Length > 0);
        Assert.Equal(["declares no select, so it ran whole for the selection"], output.Messages("disclosed"));
        Assert.Contains("whole (declares no select)", output.Stderr);
    }

    [Fact]
    public async Task A_named_only_tier_runs_only_when_named()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit") + RunnerGround.Tier("ops", "  named-only\n"));
        ground.Cases("unit", "a passed 0.01");
        ground.Cases("ops", "b passed 0.01");

        var unnamed = await ground.Run();
        Assert.True(unnamed.Exit == 0, unnamed.ToString());
        Assert.False(ground.Exists("argv-ops.txt"));

        var named = await ground.Run("--tier", "ops");
        Assert.True(named.Exit == 0, named.ToString());
        Assert.True(ground.Exists("argv-ops.txt"));
        Assert.Contains("1 tiers", named.Stderr);
    }

    [Theory]
    [InlineData(new[] { "--tier", "nope" }, "--tier names 'nope', which worktrack-test.kdl does not declare")]
    [InlineData(new[] { "--tier", "unit", "--tier", "unit" }, "--tier is given twice")]
    [InlineData(new[] { "--verbose" }, "unknown argument '--verbose'")]
    [InlineData(new[] { "reap", "now" }, "reap takes no arguments")]
    [InlineData(new[] { "services", "down" }, "services takes `up` or `status`")]
    public async Task A_command_line_the_runner_cannot_follow_is_usage(string[] args, string message)
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));

        var output = await ground.Run(args);

        Assert.Equal(CheckExitCodes.Usage, output.Exit);
        Assert.Contains(message, output.Stderr);
        Assert.Equal("", output.Stdout);
    }

    [Fact]
    public async Task A_refused_file_is_usage_naming_its_line()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit") + "retries 3\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Usage, output.Exit);
        Assert.Contains("worktrack-test.kdl line 5: 'retries' is not a node the top level takes", output.Stderr);
    }

    [Fact]
    public async Task Errors_name_the_file_they_are_about()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Write(Testwalk.Reports.ModuleMap.TestwalkFileName, RunnerGround.Tier("unit") + "retries 3\n");

        var refused = await ground.Run();
        Assert.Contains("testwalk: testwalk.kdl line 5: 'retries' is not a node the top level takes", refused.Stderr);

        ground.Write(Testwalk.Reports.ModuleMap.TestwalkFileName, RunnerGround.Tier("unit"));
        var unknown = await ground.Run("--tier", "nope");
        Assert.Contains("which testwalk.kdl does not declare", unknown.Stderr);
        Assert.DoesNotContain("worktrack-test.kdl", refused.Stderr + unknown.Stderr);
    }

    [Theory]
    [InlineData("linux", null)]
    [InlineData("windows", null)]
    [InlineData("macos", null)]
    [InlineData("other", "statewalk check")]
    public void A_system_that_cannot_run_tests_is_told_what_to_do(string system, string? says)
    {
        var why = Testwalk.Runs.HostTools.NoRunOn(system);
        if (says is null) Assert.Null(why);
        else Assert.Contains(says, why);
    }

    // Windows sets no HOME: what needs no ledger does not ask for one.
    [Theory]
    [InlineData(0, "--version")]
    [InlineData(0, "--help")]
    [InlineData(0, "init", "models", "python")]
    [InlineData(CheckExitCodes.Usage, "reap")]
    public async Task Only_what_keeps_a_ledger_needs_a_home(int exit, params string[] args)
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var stderr = new StringWriter();

        var code = await TestCommand.RunAsync(args, _ => null, ground.Repo, TimeProvider.System, new CpuPressure(), TextWriter.Null, stderr, CancellationToken.None);

        Assert.True(code == exit, stderr.ToString());
        Assert.Equal(exit != 0, stderr.ToString().Contains("HOME is not set"));
    }

    [Fact]
    public void A_missing_program_comes_with_the_step_that_gets_it()
    {
        Assert.Contains("dotnet tool install -g Statewalk", Testwalk.Runs.HostTools.NotOnPath("statewalk"));
        Assert.Equal("'my-tool' is not on this host's PATH", Testwalk.Runs.HostTools.NotOnPath("my-tool"));
    }

    // Checked before the builds: a host that cannot run the tiers learns it before they take minutes.
    [Fact]
    public async Task A_tier_that_needs_a_service_this_host_lacks_is_missing_naming_services_up()
    {
        using var ground = RunnerGround.Create(
            "build \"sh\" \"-c\" \"echo built > built.txt\"\n" +
            "postgres \"18\" {\n  migrate \"m\"\n  schema \"s\"\n  app-role \"app\"\n}\n" + RunnerGround.Tier("unit", "  needs \"postgres\"\n"));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Missing, output.Exit);
        Assert.Equal("missing", output.Result);
        Assert.Contains("this host has no postgres 18 test service", output.Stdout);
        Assert.Contains("run `testwalk services up`", output.Stdout);
        Assert.False(ground.Exists("built.txt"), "the builds ran for tiers this host cannot run");
        Assert.False(ground.Exists("argv-unit.txt"));
    }

    // A container the file names that docker does not have is up's to make: nothing is started and the run goes on.
    [Fact]
    public async Task A_needed_service_whose_container_docker_does_not_have_is_named_and_the_run_goes_on()
    {
        using var ground = RunnerGround.Create(
            "build \"sh\" \"-c\" \"echo built > built.txt\"\n" +
            "postgres \"18\" {\n  migrate \"m\"\n  schema \"s\"\n  app-role \"app\"\n}\n" + RunnerGround.Tier("unit", "  needs \"postgres\"\n"));
        var absent = $"wtt-absent-{Guid.NewGuid():N}";
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home),
            [new HostService(HostServiceKind.Postgres, "18", absent, Testwalk.Runs.LoopbackPort.Pick(), "postgres", "an-admin-password-never-used")]);

        var output = await ground.Run();

        Assert.Contains($"names {absent}, which docker does not have; `testwalk services up` makes it", output.Stderr);
        Assert.True(ground.Exists("built.txt"), "the builds did not run");
    }

    // The host's file names services by major: a Postgres 16 is not the 18 the plan declares.
    [Fact]
    public async Task A_service_at_another_major_is_missing()
    {
        using var ground = RunnerGround.Create(
            "postgres \"18\" {\n  migrate \"m\"\n  schema \"s\"\n  app-role \"app\"\n}\n" + RunnerGround.Tier("unit", "  needs \"postgres\"\n"));
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home),
            [new HostService(HostServiceKind.Postgres, "16", "unused", 1, "postgres", "an-admin-password-never-used")]);

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Missing, output.Exit);
        Assert.Contains("this host has no postgres 18 test service", output.Stdout);
    }

    [Fact]
    public async Task A_build_that_fails_runs_no_tier()
    {
        using var ground = RunnerGround.Create("build \"sh\" \"-c\" \"echo broken; exit 3\"\n" + RunnerGround.Tier("unit"));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal(["'sh -c echo broken; exit 3' (line 1) failed, exit 3: broken"], output.Messages());
        Assert.False(ground.Exists("argv-unit.txt"));
        Assert.DoesNotContain("running it again", output.Stderr);
        Assert.Contains("build  sh -c echo broken; exit 3  0.00 s  fail\n", output.Stderr.ReplaceLineEndings("\n"));
    }

    // BeagleTerm paid two ~40 s builds for one compile error: a failure the build will repeat is not run again.
    [Fact]
    public async Task A_build_that_fails_on_its_code_runs_once()
    {
        using var ground = RunnerGround.Create(
            "build \"sh\" \"-c\" \"echo x >> runs; echo 'Program.cs(3,1): error CS1002: ; expected'; exit 1\"\n" + RunnerGround.Tier("unit"));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Single(File.ReadAllLines(Path.Combine(ground.Repo, "runs")));
        Assert.DoesNotContain("running it again", output.Stderr);
    }

    // A build step's install once waited on a lock another project's run held, and the
    // land was charged a red gate. A build whose failure names the host (a lock, the network, the disk) runs once more;
    // passing then, it failed for the host, not the change.
    [Fact]
    public async Task A_build_that_fails_for_the_host_and_passes_when_run_again_passes_with_a_warning()
    {
        using var ground = RunnerGround.Create(
            "build \"sh\" \"-c\" \"if [ -e ran-once ]; then exit 0; fi; touch ran-once; echo Blocking waiting for file lock on package cache; exit 1\"\n" + RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.True(ground.Exists("argv-unit.txt"));
        Assert.Contains("failed, running it again", output.Stderr);
        Assert.Contains("ok  on the second run", output.Stderr);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile)));
        var warning = Assert.Single(summary.RootElement.GetProperty("warnings").EnumerateArray()).GetString()!;
        Assert.Contains("(line 1) failed, exit 1: Blocking waiting for file lock on package cache", warning);
        Assert.Contains("the failure was the host's (Blocking waiting for file lock on package cache), not the change's", warning);
    }

    // A build that installs Playwright's browsers fills worktrack's store, under its own lock, never HOME's ~/.cache another run may hold.
    [Fact]
    public async Task A_build_runs_with_the_host_s_browser_store()
    {
        using var ground = RunnerGround.Create(
            "build \"sh\" \"-c\" \"echo $PLAYWRIGHT_BROWSERS_PATH > store.txt; echo $PLAYWRIGHT_SKIP_BROWSER_GC > gc.txt\"\n" + RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Equal(BrowserStore.StoreUnder(ground.Home), ground.Read("store.txt").Trim());
        Assert.Equal("1", ground.Read("gc.txt").Trim());
    }

    [Fact]
    public async Task A_program_the_host_lacks_is_missing()
    {
        using var ground = RunnerGround.Create("tier \"unit\" {\n  run \"worktrack-no-such-runner\"\n  reports \"junit\"\n}\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Missing, output.Exit);
        Assert.Contains("'worktrack-no-such-runner' is not on this host's PATH", output.Json.GetProperty("reason").GetString());
    }

    // The runner's own tests run inside another run's tier, whose contract the test host inherits:
    // none of it reaches this run's tiers, which get exactly this run's.
    [Fact]
    public async Task Each_tier_gets_the_env_contract_and_its_own_reports_directory_outside_the_repository()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit") + RunnerGround.Tier("web"));
        ground.Cases("unit", "a passed 0.01");
        ground.Cases("web", "b passed 0.01");
        const string Inherited = "TESTWALK_TEST_INHERITED_FROM_AN_OUTER_RUN";
        Environment.SetEnvironmentVariable(Inherited, "outer");

        RunnerOutput output;
        try
        {
            output = await ground.Run();
        }
        finally
        {
            Environment.SetEnvironmentVariable(Inherited, null);
        }

        Assert.True(output.Exit == 0, output.ToString());
        var (unit, web) = (ground.EnvContract("unit"), ground.EnvContract("web"));
        Assert.Equal(["TESTWALK_TEST_REPORTS", "TESTWALK_TEST_ROUTES", "TESTWALK_TEST_RUN", "TESTWALK_TEST_TIER"],
            unit.Keys.Order(StringComparer.Ordinal));
        Assert.Matches("^[0-9a-z]{26}$", unit["TESTWALK_TEST_RUN"]);
        Assert.Equal(unit["TESTWALK_TEST_RUN"], web["TESTWALK_TEST_RUN"]);
        Assert.Equal(("unit", "web"), (unit["TESTWALK_TEST_TIER"], web["TESTWALK_TEST_TIER"]));
        Assert.NotEqual(unit["TESTWALK_TEST_REPORTS"], web["TESTWALK_TEST_REPORTS"]);
        Assert.False(unit["TESTWALK_TEST_REPORTS"].StartsWith(ground.Repo, StringComparison.Ordinal));
        Assert.Equal(Path.Combine(Path.GetDirectoryName(unit["TESTWALK_TEST_REPORTS"])!, "routes.jsonl"), unit["TESTWALK_TEST_ROUTES"]);
        // {reports} in the run and the variable name the same directory.
        Assert.Equal(unit["TESTWALK_TEST_REPORTS"], ground.Read("reports-unit.txt").Trim());
    }

    // The ledger names a process before it runs and the run's directory before it exists; a clean
    // run leaves neither the ledger nor the directory behind.
    [Fact]
    public async Task The_ledger_names_each_tier_s_process_while_it_runs_and_a_clean_run_removes_everything_it_names()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        var ledger = JsonDocument.Parse(ground.Read("ledger-unit.json")).RootElement;
        var resources = ledger.GetProperty("resources").EnumerateArray().ToArray();
        Assert.Equal(["directory", "process"], resources.Select(r => r.GetProperty("kind").GetString()));
        Assert.Equal(ground.Pid("unit"), resources[1].GetProperty("pid").GetInt32());
        Assert.Equal(Environment.ProcessId, ledger.GetProperty("runner").GetProperty("pid").GetInt32());
        var runDirectory = resources[0].GetProperty("path").GetString()!;
        Assert.StartsWith(runDirectory, ground.EnvContract("unit")["TESTWALK_TEST_REPORTS"]);
        Assert.False(Directory.Exists(runDirectory), "the run's directory survived it");
        Assert.Empty(Directory.GetFiles(ground.Ledgers));
    }

    // A descendant that made its own session left the tier's process group, but not the run's mark.
    [Fact]
    public async Task A_process_that_left_the_tier_s_session_is_killed_by_the_run_s_mark()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", "setsid sleep 1000 </dev/null >/dev/null 2>&1 &\necho $! > escapee.txt\n");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        var escapee = int.Parse(ground.Read("escapee.txt").Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(RunnerGround.Ended(escapee), $"the escapee {escapee} outlived the run");
    }

    // A tier's background child that holds the output pipe ends with the tier, so the run neither
    // hangs on the pipe nor leaks the child.
    [Fact]
    public async Task A_background_child_left_in_the_tier_s_group_ends_with_the_tier()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        ground.Write("then-unit.sh", "sleep 1000 &\necho $! > child.txt\n");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        var child = int.Parse(ground.Read("child.txt").Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(RunnerGround.Ended(child), $"the child {child} outlived the run");
    }
}
