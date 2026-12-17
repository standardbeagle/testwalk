using System.Text.Json;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>
/// <c>route-p95</c> and <c>per-call</c> end to end: the fake runner's tests write route records to
/// <c>WORKTRACK_TEST_ROUTES</c> the way the adapters do, and <c>worktrack test</c> judges them.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class RouteJudgeTests
{
    private static string Record(string test, string path, int ms) =>
        $"printf '%s\\n' '{{\"test\":{test},\"method\":\"GET\",\"path\":\"{path}\",\"ms\":{ms}}}' >> \"$WORKTRACK_TEST_ROUTES\"\n";

    // Two ids of one route group into one; the records reach the caller beside the tier's reports.
    [Fact]
    public async Task A_route_over_route_p95_fails_the_tier_and_its_records_reach_the_caller()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  route-p95 \"100ms\"\n"));
        ground.Cases("api", "pays passed 0.01");
        ground.Write("then-api.sh", "i=0\nwhile [ $i -lt 10 ]; do\n" + Record("\"pays\"", "/carts/41", 1500) + Record("\"pays\"", "/carts/42", 1500)
            + "i=$((i+1))\ndone\n" + Record("\"pays\"", "/health", 1));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal("GET /carts/{id} has a p95 of 1500 ms over 20 calls, over its route-p95 of 100 ms", Assert.Single(output.Messages()));
        Assert.Equal(21, File.ReadAllLines(Path.Combine(ground.Caller, "api-routes.jsonl")).Length);
    }

    // A fixture's warm-up pays each code path's first call (JIT) before any test: start-up, not the route's time.
    [Fact]
    public async Task A_route_slow_only_in_records_made_outside_a_test_passes_route_p95()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  route-p95 \"100ms\"\n"));
        ground.Cases("api", "pays passed 0.01");
        ground.Write("then-api.sh", "i=0\nwhile [ $i -lt 20 ]; do\n" + Record("null", "/carts/41", 1500) + Record("\"pays\"", "/carts/42", 5)
            + "i=$((i+1))\ndone\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Pass, output.Exit);
    }

    [Fact]
    public async Task A_tier_whose_only_route_records_were_made_outside_a_test_fails_route_p95_as_judging_nothing()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  route-p95 \"100ms\"\n"));
        ground.Cases("api", "pays passed 0.01");
        ground.Write("then-api.sh", Record("null", "/health", 1));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal("declares route-p95 but its tests wrote no route record to WORKTRACK_TEST_ROUTES from inside a test", Assert.Single(output.Messages()));
    }

    [Fact]
    public async Task A_test_over_its_calls_times_per_call_fails_naming_it()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  per-call \"50ms\"\n"));
        ground.Cases("api", "pays passed 1.2", "lists passed 0.04");
        ground.Write("then-api.sh", Record("\"pays\"", "/pay", 5) + Record("\"pays\"", "/pay", 5));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal("c.pays took 1.20 s, over per-call 50 ms × 2 calls = 0.10 s", Assert.Single(output.Messages()));
    }

    [Fact]
    public async Task A_malformed_route_line_makes_the_tier_unreadable_naming_the_line()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  per-call \"1s\"\n"));
        ground.Cases("api", "pays passed 0.01");
        ground.Write("then-api.sh", Record("\"pays\"", "/pay", 5) + "echo '{\"test\":\"pays\"' >> \"$WORKTRACK_TEST_ROUTES\"\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Unreadable, output.Exit);
        Assert.StartsWith("tier 'api': routes.jsonl line 2 is not JSON", output.Json.GetProperty("reason").GetString());
    }

    private static string Counted(string path, long statements, long rowsRead, long rowsWritten, long writes, long repeats) =>
        $"printf '%s\\n' '{{\"test\":\"pays\",\"method\":\"POST\",\"path\":\"{path}\",\"ms\":1,\"statements\":{statements},\"rows_read\":{rowsRead},\"rows_written\":{rowsWritten},\"write_statements\":{writes},\"repeat_reads\":{repeats}}}' >> \"$WORKTRACK_TEST_ROUTES\"\n";

    [Fact]
    public async Task A_tier_that_declares_query_cost_fails_on_an_n_plus_one_with_no_re_measure()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  query-cost\n"));
        ground.Cases("api", "pays passed 0.01");
        ground.Write("then-api.sh", Counted("/graphql/projects", 2, 5, 0, 0, 0) + Counted("/graphql/projects", 51, 250, 0, 0, 0));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Equal("POST /graphql/projects reads grow with its rows: 2 reads for 5 rows (routes.jsonl line 1), 51 reads for 250 rows (line 2)", Assert.Single(output.Messages()));
        Assert.Equal(["api"], output.Json.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("path").GetString()));
        Assert.DoesNotContain("re-measuring", output.Stderr);
    }

    // The numbers reach the console beside each route and the summary beside the tier, and what no record could show stays in the pass.
    [Fact]
    public async Task A_passing_tier_lists_each_route_s_numbers_and_discloses_what_it_could_not_judge()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  query-cost\n"));
        ground.Cases("api", "pays passed 0.01");
        ground.Write("then-api.sh", Counted("/graphql/projects", 2, 2, 0, 0, 0) + Counted("/graphql/projects", 4, 601, 0, 0, 0)
            + Counted("/graphql/batch", 5, 1, 100, 2, 0) + Counted("/graphql/one", 3, 8, 0, 0, 0));

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("api  query-cost  POST /graphql/projects  2 requests  6 statements  6 reads  603 rows read  0 rows written  0 write statements  0 repeat reads  cache 1.00  batch -", output.Stderr);
        Assert.Contains("api  query-cost  POST /graphql/batch  1 requests  5 statements  3 reads  1 rows read  100 rows written  2 write statements  0 repeat reads  cache 1.00  batch 50.0  round trips not judged", output.Stderr);
        Assert.Contains("api  query-cost  total  4 requests  14 statements  12 reads  612 rows read  100 rows written  2 write statements  0 repeat reads  cache 1.00  batch 50.0", output.Stderr);
        Assert.Equal(
            ["POST /graphql/batch not judged for round trips: its 1 request read 1 rows, never 10x apart", "POST /graphql/one not judged for round trips: its 1 request read 8 rows, never 10x apart"],
            output.Messages("disclosed"));
        Assert.Contains("api  query-cost  not judged  POST /graphql/one not judged for round trips: its 1 request read 8 rows, never 10x apart", output.Stderr);

        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(ground.Caller, TestRun.SummaryFile))).RootElement;
        var cost = summary.GetProperty("tiers")[0].GetProperty("queryCost");
        Assert.Equal(1, cost.GetProperty("total").GetProperty("cacheScore").GetDouble());
        Assert.Equal(50, cost.GetProperty("total").GetProperty("batchScore").GetDouble());
        var batch = cost.GetProperty("routes").EnumerateArray().Single(r => r.GetProperty("route").GetString() == "POST /graphql/batch");
        Assert.False(batch.GetProperty("growthJudged").GetBoolean());
        Assert.Equal(100, batch.GetProperty("measure").GetProperty("rowsWritten").GetInt64());
        Assert.Equal(["POST /graphql/batch not judged for round trips: its 1 request read 1 rows, never 10x apart", "POST /graphql/one not judged for round trips: its 1 request read 8 rows, never 10x apart"],
            summary.GetProperty("tiers")[0].GetProperty("notJudged").EnumerateArray().Select(n => n.GetString()));
    }

    [Fact]
    public async Task A_declaring_tier_whose_records_carry_no_counts_is_unreadable_not_passed()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("api", "  query-cost\n"));
        ground.Cases("api", "pays passed 0.01");
        ground.Write("then-api.sh", Record("\"pays\"", "/pay", 5));

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Unreadable, output.Exit);
        Assert.StartsWith("tier 'api': 1 of its 1 route records carry no query counts, first routes.jsonl line 1 (GET /pay)", output.Json.GetProperty("reason").GetString());
    }
}
