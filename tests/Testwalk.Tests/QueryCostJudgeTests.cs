using System.Collections.Immutable;
using Testwalk.Reports;
using Testwalk.Git;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// <c>query-cost</c> over route records. The counts named <c>bifrost</c> are what the design's probe
/// measured from real BifrostQL on real Postgres: the line must pass what the real fast path does and
/// fail what a real per-row loop does.
/// </summary>
[Trait("Tier", "Unit")]
public sealed class QueryCostJudgeTests
{
    private const string Route = "/graphql/projects";
    private static readonly ProcessOutput Exit0 = new(0, "", "");
    private static readonly TestTier Declared =
        TestPlanFile.Read("tier \"api\" {\n  run \"runner\"\n  reports \"junit\"\n  query-cost\n}\n").Tiers.Single();
    private static readonly ImmutableArray<TestCaseResult> Passed = [new("c.t", "t", TestOutcome.Passed, TimeSpan.FromSeconds(0.01), "r.xml")];

    private static TierVerdict Judged(ImmutableArray<RouteRecord> routes, TestTier? tier = null, ImmutableArray<TestCaseResult>? cases = null,
        TierSelection selection = TierSelection.None) =>
        TierJudge.Judge(tier ?? Declared, selection, Exit0, cases ?? Passed, routes, null, TimeSpan.FromSeconds(0.1), new HostLoad(0, 1));

    private static RouteRecord Request(int line, long statements, long rowsRead = 0, long rowsWritten = 0, long writes = 0, long repeats = 0, string route = Route) =>
        new(line, "t", "POST", route, 1, new QueryCounts(statements, rowsRead, rowsWritten, writes, repeats));

    private static Finding OnlyFinding(TierVerdict verdict) => Assert.Single(Assert.IsType<CheckResult.Fail>(verdict.Result).Findings);

    private static string[] Disclosed(TierVerdict verdict) => [.. verdict.Disclosed.Select(f => f.Message)];

    // bifrost: two aliases of one read in one document.
    [Fact]
    public void A_request_that_reads_the_same_statement_twice_fails_naming_tier_route_and_numbers()
    {
        var verdict = Judged([Request(3, 4, rowsRead: 12, repeats: 2)]);

        var finding = OnlyFinding(verdict);
        Assert.Equal("api", finding.Path);
        Assert.Equal("POST /graphql/projects re-reads: 2 of its 4 reads repeated one its request had made, most 2 in one request (routes.jsonl line 3), read cache score 0.50",
            finding.Message);
        Assert.False(verdict.FailsOnTimeAlone);
    }

    // bifrost: raw N+1 through the counter, one parent and fifty.
    [Fact]
    public void Reads_that_grow_with_the_rows_fail_naming_the_two_requests()
    {
        var verdict = Judged([Request(1, 2, rowsRead: 5), Request(2, 51, rowsRead: 250)]);

        Assert.Equal("POST /graphql/projects reads grow with its rows: 2 reads for 5 rows (routes.jsonl line 1), 51 reads for 250 rows (line 2)",
            OnlyFinding(verdict).Message);
        Assert.False(verdict.FailsOnTimeAlone);
    }

    // bifrost: a flat list and a joined list, one statement per table however many rows.
    [Theory]
    [InlineData(2, 2, 2, 101)]
    [InlineData(4, 7, 4, 601)]
    [InlineData(2, 2, 4, 601)]
    public void Reads_that_stay_flat_as_rows_grow_pass_and_the_route_counts_as_judged(long lowReads, long lowRows, long highReads, long highRows)
    {
        var verdict = Judged([Request(1, lowReads, rowsRead: lowRows), Request(2, highReads, rowsRead: highRows)]);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
        Assert.True(Assert.Single(verdict.QueryCost!.Routes).GrowthJudged);
        Assert.DoesNotContain(Disclosed(verdict), m => m.Contains("POST /graphql/projects", StringComparison.Ordinal));
    }

    // Ten times the rows is the span. Nine more reads is the least an N+1 grows over that span (one
    // parent to ten), so a constant difference under it passes. Past that the growth must also come
    // to a read per 100 rows: pages of 100 rows or more are a batched read, not an N+1.
    [Theory]
    [InlineData(1, 1, 9, 10, true)]
    [InlineData(1, 1, 10, 10, false)]
    [InlineData(1, 0, 9, 10, true)]
    [InlineData(1, 0, 10, 10, false)]
    [InlineData(2, 1, 30, 5000, true)]
    [InlineData(2, 1, 52, 5000, false)]
    [InlineData(2, 10, 60, 99, true)]
    public void The_line_between_a_constant_difference_and_growth(long lowReads, long lowRows, long highReads, long highRows, bool passes)
    {
        var verdict = Judged([Request(1, lowReads, rowsRead: lowRows), Request(2, highReads, rowsRead: highRows)]);

        Assert.Equal(passes, verdict.Result is CheckResult.Pass);
    }

    // A rejected request reads nothing: no shape to compare a real read against.
    [Fact]
    public void A_request_that_read_nothing_is_no_baseline_for_growth()
    {
        var verdict = Judged([Request(1, 0), Request(2, 12, rowsRead: 500)]);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
        Assert.False(Assert.Single(verdict.QueryCost!.Routes).GrowthJudged);
    }

    [Fact]
    public void A_route_whose_rows_never_span_ten_times_is_disclosed_as_not_judged()
    {
        var verdict = Judged([Request(1, 2, rowsRead: 5), Request(2, 30, rowsRead: 49)]);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
        Assert.False(Assert.Single(verdict.QueryCost!.Routes).GrowthJudged);
        Assert.Contains("POST /graphql/projects not judged for round trips: its 2 requests read 5 to 49 rows, never 10x apart", Disclosed(verdict));
    }

    [Fact]
    public void A_route_that_read_nothing_has_no_growth_to_disclose()
    {
        var verdict = Judged([Request(1, 0, route: "/ready")]);

        Assert.DoesNotContain(Disclosed(verdict), m => m.Contains("/ready", StringComparison.Ordinal));
    }

    // Under the bulk threshold Bifrost writes row by row by design; those statements are the batch
    // rule's to judge, so they must not read as reads growing with rows.
    [Fact]
    public void Write_statements_do_not_count_as_reads_that_grow()
    {
        var verdict = Judged([Request(1, 1, rowsWritten: 1, writes: 1), Request(2, 49, rowsWritten: 49, writes: 49)]);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
    }

    // bifrost: a 60-row batch through a raw per-row loop.
    [Fact]
    public void A_batch_written_row_by_row_fails_naming_its_numbers()
    {
        var verdict = Judged([Request(7, 60, rowsWritten: 60, writes: 60)]);

        Assert.Equal("POST /graphql/projects writes a batch row by row: 60 rows in 60 write statements (routes.jsonl line 7), batch score 1.0, where 50 rows or more take at least 10 rows per write statement",
            OnlyFinding(verdict).Message);
        Assert.False(verdict.FailsOnTimeAlone);
    }

    // bifrost: COPY into staging and INSERT from it at 50 and 100 rows, the batch update at 50, a mixed batch of 60.
    [Theory]
    [InlineData(5, 1, 100, 2)]
    [InlineData(5, 1, 200, 2)]
    [InlineData(5, 51, 100, 2)]
    [InlineData(7, 41, 120, 4)]
    public void Bifrost_s_bulk_path_passes_and_judges_batch_writes(long statements, long rowsRead, long rowsWritten, long writes)
    {
        var verdict = Judged([Request(1, statements, rowsRead, rowsWritten, writes)]);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
        Assert.DoesNotContain(Disclosed(verdict), m => m.StartsWith("batch writes not judged", StringComparison.Ordinal));
    }

    // bifrost: 49 rows, one under the threshold its bulk path starts at.
    [Fact]
    public void A_tier_that_never_wrote_a_batch_says_batch_writes_went_unjudged()
    {
        var verdict = Judged([Request(1, 49, rowsWritten: 49, writes: 49)]);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
        Assert.Contains("batch writes not judged: no request wrote 50 rows, the most was 49", Disclosed(verdict));
    }

    [Fact]
    public void Each_route_and_the_tier_carry_their_numbers_and_scores()
    {
        var report = Judged([
            Request(1, 10, rowsRead: 8, repeats: 0),
            Request(2, 5, rowsRead: 8, rowsWritten: 100, writes: 2),
            Request(3, 1, rowsWritten: 1, writes: 1, route: "/graphql/tasks"),
        ]).QueryCost!;

        Assert.Equal(["/graphql/projects", "/graphql/tasks"], report.Routes.Select(r => r.Route.Split(' ')[1]));
        var projects = report.Routes[0].Measure;
        Assert.Equal(new QueryCostMeasure(2, 15, 16, 100, 2, 0), projects);
        Assert.Equal(13, projects.Reads);
        Assert.Equal(1, projects.CacheScore);
        Assert.Equal(50, projects.BatchScore);
        var tasks = report.Routes[1].Measure;
        Assert.Null(tasks.CacheScore);
        Assert.Equal(1, tasks.BatchScore);
        Assert.Equal(new QueryCostMeasure(3, 16, 16, 101, 3, 0), report.Total);
    }

    [Fact]
    public void A_record_with_no_counts_makes_a_declaring_tier_unreadable_rather_than_an_empty_pass()
    {
        var verdict = Judged([Request(1, 2, rowsRead: 5), new RouteRecord(2, "t", "GET", "/old", 1)]);

        Assert.Equal("tier 'api': 1 of its 2 route records carry no query counts, first routes.jsonl line 2 (GET /old): the test host must answer every request with its counts in the x-worktrack-query-cost header",
            Assert.IsType<CheckResult.Unreadable>(verdict.Result).Reason);
    }

    // An unhandled exception answers a bare 500 with no header: the failed test is what happened.
    [Fact]
    public void A_record_with_no_counts_does_not_hide_a_tier_that_failed_anyway()
    {
        var verdict = Judged([new RouteRecord(1, "t", "GET", "/boom", 1)],
            cases: [new TestCaseResult("c.t", "t", TestOutcome.Failed, TimeSpan.FromSeconds(0.01), "r.xml")]);

        var findings = Assert.IsType<CheckResult.Fail>(verdict.Result).Findings;
        Assert.Equal(2, findings.Length);
        Assert.Equal("c.t failed", findings[0].Message);
        Assert.StartsWith("1 of its 1 route records carry no query counts", findings[1].Message);
    }

    [Fact]
    public void A_whole_tier_with_no_record_fails_where_a_selection_only_says_so()
    {
        Assert.Contains("declares query-cost but its tests wrote no route record to WORKTRACK_TEST_ROUTES", OnlyFinding(Judged([])).Message);

        var selected = Judged([], selection: TierSelection.Selected);
        Assert.IsType<CheckResult.Pass>(selected.Result);
        Assert.Contains("query-cost judged nothing: the selection made no request", Disclosed(selected));
    }

    // Every record counted and every count zero is a counter watching no connection.
    [Fact]
    public void A_whole_tier_whose_requests_counted_no_statement_fails_where_a_selection_only_says_so()
    {
        ImmutableArray<RouteRecord> uncounted = [Request(1, 0), Request(2, 0, route: "/ready")];

        Assert.Contains("declares query-cost but its 2 requests counted no statement", OnlyFinding(Judged(uncounted)).Message);

        var selected = Judged(uncounted, selection: TierSelection.Selected);
        Assert.IsType<CheckResult.Pass>(selected.Result);
        Assert.Contains("query-cost judged nothing: the selection's 2 requests counted no statement", Disclosed(selected));
    }

    // The agent told this works inside its own project, where the runner's design cannot be read.
    [Fact]
    public void The_fix_for_a_counter_that_counted_nothing_says_all_a_project_must_do()
    {
        var fix = OnlyFinding(Judged([Request(1, 0)])).Fix;

        Assert.Contains("x-worktrack-query-cost", fix);
        foreach (var field in new[] { "statements", "rows_read", "rows_written", "write_statements", "repeat_reads" }) Assert.Contains(field, fix);
        Assert.DoesNotContain("DESIGN.md", fix);
    }

    [Fact]
    public void A_tier_that_does_not_declare_it_judges_no_count_and_reads_old_records()
    {
        var undeclared = TestPlanFile.Read("tier \"api\" {\n  run \"runner\"\n  reports \"junit\"\n}\n").Tiers.Single();

        var verdict = Judged([Request(1, 60, rowsWritten: 60, writes: 60, repeats: 0), new RouteRecord(2, "t", "GET", "/old", 1)], undeclared);

        Assert.IsType<CheckResult.Pass>(verdict.Result);
        Assert.Null(verdict.QueryCost);
        Assert.Empty(verdict.Disclosed);
    }
}
