using System.Collections.Immutable;
using Testwalk.Reports;
using Testwalk.Git;
using Testwalk.Engine;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class TierJudgeTests
{
    private static readonly ProcessOutput Exit0 = new(0, "", "");
    private static readonly ProcessOutput Exit1 = new(1, "", "");

    private static TestTier Tier(string body = "", string reports = "junit") =>
        TestPlanFile.Read($"tier \"unit\" {{\n  run \"runner\"\n  reports \"{reports}\"\n{body}}}\n").Tiers.Single();

    private static ImmutableArray<TestCaseResult> Cases(int count, double seconds, TestOutcome outcome = TestOutcome.Passed) =>
        [.. Enumerable.Range(0, count).Select(i => new TestCaseResult($"T.t{i}", $"T.t{i}", outcome, TimeSpan.FromSeconds(seconds), "r.xml"))];

    // A host whose CPU never stalled: every line is judged as the file writes it.
    private static readonly HostLoad Idle = new(0, 1);

    private static TierVerdict Judged(TestTier tier, ImmutableArray<TestCaseResult> cases, ProcessOutput? output = null,
        TierSelection selection = TierSelection.None, TimeSpan wall = default, ImmutableArray<RouteRecord> routes = default,
        BundleMeasure? bundle = null, HostLoad? load = null, bool unmeasured = false) =>
        TierJudge.Judge(tier, selection, output ?? Exit0, cases, routes.IsDefault ? [] : routes, bundle, wall, unmeasured ? null : load ?? Idle);

    private static CheckResult Judge(TestTier tier, ImmutableArray<TestCaseResult> cases, ProcessOutput? output = null,
        TierSelection selection = TierSelection.None, TimeSpan wall = default, ImmutableArray<RouteRecord> routes = default,
        BundleMeasure? bundle = null) =>
        Judged(tier, cases, output, selection, wall, routes, bundle).Result;

    private static TestCaseResult Case(string name, double seconds) =>
        new($"c.{name}", name, TestOutcome.Passed, TimeSpan.FromSeconds(seconds), "r.xml");

    private static IEnumerable<RouteRecord> Calls(int count, string? test, string route, double ms) =>
        Enumerable.Range(0, count).Select(_ => new RouteRecord(1, test, "GET", route, ms));

    [Fact]
    public void A_tier_whose_tests_all_passed_passes_with_its_numbers()
    {
        var verdict = TierJudge.Judge(Tier(), TierSelection.None, Exit0,
            [.. Cases(3, 0.5), new TestCaseResult("T.skip", "T.skip", TestOutcome.Skipped, null, "r.xml")], [], null, TimeSpan.FromSeconds(4), Idle);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
        Assert.Equal(new TierMeasure(3, 0, 1, TimeSpan.FromSeconds(1.5), 2, TimeSpan.FromSeconds(4)), verdict.Measure);
    }

    [Fact]
    public void A_failed_test_fails_the_tier_and_is_named_with_the_command_that_reruns_it()
    {
        var result = Judge(Tier("  select \"{select}\"\n"), [.. Cases(2, 0.1), new TestCaseResult("T.broken", "T.broken", TestOutcome.Failed, null, "r.xml")], Exit1);

        var finding = Assert.Single(Assert.IsType<CheckResult.Fail>(result).Findings);
        Assert.Equal(new Finding("unit", "T.broken failed", "testwalk --tier unit --select T.broken"), finding);
    }

    [Fact]
    public void Every_failure_is_named()
    {
        var findings = Assert.IsType<CheckResult.Fail>(Judge(Tier(), Cases(25, 0.1, TestOutcome.Failed), Exit1)).Findings;

        Assert.Equal(25, findings.Length);
        Assert.Equal("T.t24 failed", findings[24].Message);
    }

    // A build or load error before any test ran leaves reports naming no failure; the exit still fails it.
    [Fact]
    public void An_exit_that_is_not_0_with_no_failed_test_fails_the_tier_quoting_the_output()
    {
        var result = Judge(Tier(), Cases(1, 0.1), new ProcessOutput(2, "", "could not load the assembly"));

        var finding = Assert.Single(Assert.IsType<CheckResult.Fail>(result).Findings);
        Assert.Contains("exit 2: could not load the assembly", finding.Message);
    }

    // The program under test can be the one with the detector, and its exit nobody's: the race is no pass.
    [Theory]
    [InlineData("none", 0)]
    [InlineData("junit", 0)]
    [InlineData("none", 66)]
    public void A_race_no_test_tells_is_a_failed_result_with_its_report(string reports, int exit)
    {
        var tests = reports == "none" ? 0 : 2;

        var verdict = Judged(Tier(reports == "none" ? "" : "  floor 1000\n", reports), Cases(tests, 0.0001), new ProcessOutput(exit, "", RaceReportsTests.Tsan));

        var findings = Assert.IsType<CheckResult.Fail>(verdict.Result).Findings;
        Assert.StartsWith("data race at bump.cpp:9 and t.cpp:4 failed: data race: write at t.cpp:4", findings[0].Message);
        Assert.Contains("WARNING: ThreadSanitizer: data race (pid=3472878)", findings[0].Message);
        Assert.Equal(exit == 0 ? 1 : 2, findings.Length);
        var failure = Assert.Single(verdict.Failures);
        Assert.Equal("data race at bump.cpp:9 and t.cpp:4", failure.Name);
        Assert.Contains("Location is global 'n'", failure.Trace);
        Assert.Equal((tests + 1, 1), (verdict.Measure.Ran, verdict.Measure.Failed));
        Assert.False(verdict.FailsOnTimeAlone);
    }

    // No test has its name, so a selection of it would run nothing.
    [Fact]
    public void A_drivers_race_of_no_test_is_run_again_with_its_whole_tier()
    {
        var race = new TestCaseResult("r/c: data race at c.go:6 and c.go:7", "", TestOutcome.Failed, null, "r.xml") { Message = "data race", Trace = RaceReportsTests.GoOutside };

        var finding = Assert.IsType<CheckResult.Fail>(Judged(Tier("  select \"{select}\"\n"), [race], new ProcessOutput(1, "", "")).Result).Findings[0];

        Assert.Equal("testwalk --tier unit", finding.Fix);
    }

    [Fact]
    public void A_race_that_a_failed_test_tells_is_told_once()
    {
        var test = new TestCaseResult("a.TestPar1", "TestPar1", TestOutcome.Failed, null, "r.xml") { Message = "Failed", Trace = RaceReportsTests.GoInATest };

        var verdict = Judged(Tier(), [test], new ProcessOutput(1, RaceReportsTests.GoInATest + "\n" + RaceReportsTests.GoOutside, ""));

        Assert.Equal(["a.TestPar1", "data race at c.go:6 and c.go:7"], verdict.Failures.Select(f => f.Name));
        Assert.Equal(2, Assert.IsType<CheckResult.Fail>(verdict.Result).Findings.Length);
    }

    [Fact]
    public void Reports_declared_and_no_test_ran_is_vacuous()
    {
        Assert.IsType<CheckResult.Vacuous>(Judge(Tier(), Cases(2, 0.1, TestOutcome.Skipped)));
    }

    // The selection's tests may all live in another tier; the run, not the tier, judges an empty selection.
    [Fact]
    public void A_selected_tier_that_ran_no_test_passes()
    {
        Assert.IsType<CheckResult.Pass>(Judge(Tier("  select \"{select}\"\n"), [], selection: TierSelection.Selected));
    }

    [Fact]
    public void A_tier_with_reports_none_is_judged_by_its_exit_alone()
    {
        Assert.IsType<CheckResult.Pass>(Judge(Tier(reports: "none"), []));
        Assert.IsType<CheckResult.Fail>(Judge(Tier(reports: "none"), [], Exit1));
    }

    [Fact]
    public void A_rate_at_or_over_the_floor_passes()
    {
        // 3000 tests in 2.4 s is 1250/s.
        Assert.IsType<CheckResult.Pass>(Judge(Tier("  floor 1000\n"), Cases(3000, 0.0008)));
    }

    [Fact]
    public void A_rate_under_the_floor_fails_naming_the_rate()
    {
        // 100 tests in 3 s is 33/s.
        var finding = Assert.Single(Assert.IsType<CheckResult.Fail>(Judge(Tier("  floor 1000\n"), Cases(100, 0.03))).Findings);

        Assert.Equal("100 tests in 3.00 s is 33/s, under its floor of 1000/s", finding.Message);
    }

    // 1.9 s of summed test time is host noise: its 5/s meets a floor of 1000.
    [Fact]
    public void A_rate_measured_over_under_two_seconds_meets_any_floor()
    {
        Assert.IsType<CheckResult.Pass>(Judge(Tier("  floor 1000\n"), Cases(10, 0.19)));
        Assert.IsType<CheckResult.Fail>(Judge(Tier("  floor 1000\n"), Cases(10, 0.2)));
    }

    [Fact]
    public void A_floor_over_reports_that_give_no_duration_is_unreadable()
    {
        var result = Judge(Tier("  floor 10\n"), [new TestCaseResult("T.a", "T.a", TestOutcome.Passed, null, "r.xml")]);

        Assert.Contains("give no duration for 1 of its 1 tests", Assert.IsType<CheckResult.Unreadable>(result).Reason);
    }

    [Fact]
    public void A_wall_clock_over_the_tier_s_budget_fails_it()
    {
        var tier = Tier("  budget \"5s\"\n  tolerance 1\n");

        Assert.IsType<CheckResult.Pass>(Judge(tier, Cases(1, 0.1), wall: TimeSpan.FromSeconds(5)));
        var finding = Assert.Single(Assert.IsType<CheckResult.Fail>(Judge(tier, Cases(1, 0.1), wall: TimeSpan.FromSeconds(6))).Findings);
        Assert.Equal("took 6.00 s, over its budget of 5s", finding.Message);
    }

    // A time the host's load can stretch is re-measured; a failed test or a bundle over its size is the change's, whatever the load.
    [Fact]
    public void A_tier_that_fails_on_its_times_alone_says_so_and_one_with_a_failed_test_or_a_bundle_does_not()
    {
        var tier = Tier("  floor 1000\n  budget \"5s\"\n  bundle \"web\" \"1kB\"\n");
        TierVerdict Judged(ImmutableArray<TestCaseResult> cases, ProcessOutput output, long gzip) =>
            TierJudge.Judge(tier, TierSelection.None, output, cases, [], new BundleMeasure(gzip, []), TimeSpan.FromSeconds(6), Idle);

        Assert.True(Judged(Cases(100, 0.03), Exit0, 10).FailsOnTimeAlone);
        Assert.False(Judged([.. Cases(100, 0.03), new TestCaseResult("T.broken", "T.broken", TestOutcome.Failed, TimeSpan.Zero, "r.xml")], Exit1, 10).FailsOnTimeAlone);
        Assert.False(Judged(Cases(100, 0.03), Exit0, 5000).FailsOnTimeAlone);
    }

    // Nearest rank over 20 calls is the 19th fastest: one slow call in 20 is inside p95, two are not.
    [Fact]
    public void Route_p95_is_the_nearest_rank_of_each_method_and_route()
    {
        var tier = Tier("  route-p95 \"100ms\"\n  tolerance 1\n");
        var cases = Cases(1, 0.1);

        Assert.IsType<CheckResult.Pass>(Judge(tier, cases, routes: [.. Calls(19, "t0", "/carts/{id}", 10), .. Calls(1, "t0", "/carts/{id}", 500)]));
        var fail = Assert.IsType<CheckResult.Fail>(Judge(tier, cases,
            routes: [.. Calls(18, "t0", "/carts/{id}", 10), .. Calls(2, "t0", "/carts/{id}", 500), .. Calls(1, "t0", "/health", 1)]));
        Assert.Equal("GET /carts/{id} has a p95 of 500 ms over 20 calls, over its route-p95 of 100 ms", Assert.Single(fail.Findings).Message);
    }

    [Fact]
    public void Route_p95_over_no_record_is_a_finding_unless_a_selection_ran()
    {
        var tier = Tier("  route-p95 \"100ms\"\n");

        var finding = Assert.Single(Assert.IsType<CheckResult.Fail>(Judge(tier, Cases(1, 0.1))).Findings);
        Assert.Contains("declares route-p95 but its tests wrote no route record to TESTWALK_TEST_ROUTES", finding.Message);
        Assert.IsType<CheckResult.Pass>(Judge(tier, Cases(1, 0.1), selection: TierSelection.Selected));
    }

    // No load writes a missing route record: a re-measure cannot change it, and a busy host must not turn it into host_busy.
    [Fact]
    public void Route_p95_over_no_record_does_not_fail_on_times_alone()
    {
        var verdict = Judged(Tier("  route-p95 \"100ms\"\n"), Cases(1, 0.1));

        Assert.IsType<CheckResult.Fail>(verdict.Result);
        Assert.False(verdict.FailsOnTimeAlone);
    }

    // A test may take its calls times per-call, and one per-call when it made none; a call made outside a test is no test's.
    [Fact]
    public void Per_call_allows_each_test_its_recorded_calls_times_per_call()
    {
        var tier = Tier("  per-call \"500ms\"\n  tolerance 1\n");
        ImmutableArray<RouteRecord> routes = [.. Calls(3, "pays", "/pay", 1), .. Calls(5, null, "/seed", 1)];

        Assert.IsType<CheckResult.Pass>(Judge(tier, [Case("pays", 1.5), Case("lists", 0.5)], routes: routes));
        var fail = Assert.IsType<CheckResult.Fail>(Judge(tier, [Case("pays", 1.6), Case("lists", 0.6)], routes: routes));
        Assert.Equal(
            ["c.pays took 1.60 s, over per-call 500 ms × 3 calls = 1.50 s", "c.lists took 0.60 s, over per-call 500 ms (it recorded no call, and is allowed one)"],
            fail.Findings.Select(f => f.Message));
    }

    [Fact]
    public void A_record_naming_no_test_or_a_name_two_tests_share_is_unreadable()
    {
        var tier = Tier("  per-call \"500ms\"\n");

        var unknown = Judge(tier, [Case("pays", 0.1)], routes: [new RouteRecord(4, "c.pays", "GET", "/pay", 1)]);
        Assert.Contains("routes.jsonl line 4 names the test 'c.pays', which no test in its reports is named; a record's test must equal the report's TRX testName or JUnit name (without its classname)",
            Assert.IsType<CheckResult.Unreadable>(unknown).Reason);

        var shared = Judge(tier, [Case("pays", 0.1), Case("pays", 0.1) with { Name = "d.pays" }], routes: [new RouteRecord(2, "pays", "GET", "/pay", 1)]);
        Assert.Contains("which 2 tests in its reports are named, so its calls cannot be charged to one", Assert.IsType<CheckResult.Unreadable>(shared).Reason);
    }

    [Fact]
    public void Per_call_over_reports_that_give_no_duration_is_unreadable()
    {
        var result = Judge(Tier("  per-call \"500ms\"\n"), [new TestCaseResult("c.a", "a", TestOutcome.Passed, null, "r.xml")]);

        Assert.Contains("declares per-call but its reports give no duration for 1 of its 1 tests", Assert.IsType<CheckResult.Unreadable>(result).Reason);
    }

    [Fact]
    public void A_bundle_over_its_limit_fails_naming_its_files_largest_first()
    {
        var tier = Tier("  bundle \"dist\" \"200kB\"\n");
        BundleMeasure Measure(long total) => new(total,
            [new("a.js", 150_000), new("b.css", 40_000), new("c.js", 10_000), new("d.js", total - 200_000)]);

        Assert.IsType<CheckResult.Pass>(Judge(tier, Cases(1, 0.1), bundle: Measure(200_000)));
        var finding = Assert.Single(Assert.IsType<CheckResult.Fail>(Judge(tier, Cases(1, 0.1), bundle: Measure(200_001))).Findings);
        Assert.Equal("the 4 .js and .css files under dist gzip to 200.0 kB, over its bundle of 200.0 kB, largest first: a.js 150.0 kB, b.css 40.0 kB, c.js 10.0 kB, d.js 1 B", finding.Message);
    }

    // The lines catch an order of magnitude, not noise: 1.1 times a budget warns, 10.5 times fails.
    [Fact]
    public void A_time_over_its_line_within_the_tolerance_is_a_warning_and_past_it_a_finding()
    {
        var tier = Tier("  budget \"1s\"\n");

        var warned = Judged(tier, Cases(1, 0.1), wall: TimeSpan.FromSeconds(1.1));
        Assert.IsType<CheckResult.Pass>(warned.Result);
        Assert.Equal("took 1.10 s, over its budget of 1s: 1.1× its line, within its tolerance of 10×", Assert.Single(warned.Warnings));
        Assert.Equal("took 10.50 s, over its budget of 1s",
            Assert.Single(Assert.IsType<CheckResult.Fail>(Judge(tier, Cases(1, 0.1), wall: TimeSpan.FromSeconds(10.5))).Findings).Message);
    }

    // A load factor of 2 doubles the line: 1.9 times a budget is 0.95 times what the busy host allows.
    [Fact]
    public void A_line_is_scaled_by_the_host_s_load_before_it_is_judged()
    {
        var tier = Tier("  budget \"1s\"\n  tolerance 1\n");

        var judged = Judged(tier, Cases(1, 0.1), wall: TimeSpan.FromSeconds(1.9), load: new HostLoad(0.5, 2));

        Assert.IsType<CheckResult.Pass>(judged.Result);
        Assert.Empty(judged.Warnings);
        Assert.Equal("took 2.10 s, over its budget of 1s (2.00 s at load 2.00)", Assert.Single(Assert.IsType<CheckResult.Fail>(
            Judged(tier, Cases(1, 0.1), wall: TimeSpan.FromSeconds(2.1), load: new HostLoad(0.5, 2)).Result).Findings).Message);
    }

    // Under 20 calls the nearest-rank p95 is the slowest call: a measured POST /api/clients, 63.4 ms over 3 calls.
    [Fact]
    public void A_route_called_fewer_than_twenty_times_is_warned_about_not_judged()
    {
        var tier = Tier("  route-p95 \"100ms\"\n");

        var warned = Judged(tier, Cases(1, 0.1), routes: [.. Calls(19, "t0", "/clients", 5000)]);
        Assert.IsType<CheckResult.Pass>(warned.Result);
        Assert.Equal("GET /clients has 19 calls, too few for a p95 (at least 20); its slowest took 5000 ms, over its route-p95 of 100 ms",
            Assert.Single(warned.Warnings));
        Assert.IsType<CheckResult.Fail>(Judge(tier, Cases(1, 0.1), routes: [.. Calls(20, "t0", "/clients", 5000)]));
    }

    [Fact]
    public void On_a_host_whose_load_went_unmeasured_every_time_is_a_warning()
    {
        var judged = Judged(Tier("  budget \"1s\"\n"), Cases(1, 0.1), wall: TimeSpan.FromSeconds(60), unmeasured: true);

        Assert.IsType<CheckResult.Pass>(judged.Result);
        Assert.Equal("took 60.00 s, over its budget of 1s (load unmeasured, so a warning)", Assert.Single(judged.Warnings));
    }

    [Fact]
    public void Cpu_pressure_is_the_some_line_s_total_and_a_load_its_share_of_the_wall()
    {
        var total = CpuPressure.ParseSomeTotal("some avg10=6.13 avg60=5.27 avg300=7.50 total=10061012778\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n");

        Assert.Equal(TimeSpan.FromMicroseconds(10_061_012_778), total);
        Assert.Equal(new HostLoad(0.5, 2), HostLoad.Over(total, total + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)));
        Assert.Null(HostLoad.Over(null, total, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void A_tman_stop_is_passed_on_as_stopped()
    {
        var result = Judge(Tier(), Cases(1, 0.1, TestOutcome.Failed), new ProcessOutput(124, "", ""));

        Assert.Equal(124, Assert.IsType<CheckResult.Stopped>(result).ExitCode);
    }
}
