using System.Collections.Immutable;
using System.Globalization;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// What a set of requests cost the database, summed from their <see cref="QueryCounts"/>.
/// <see cref="CacheScore"/> is 1 less the share of reads that repeated one their request had
/// already made, <see cref="BatchScore"/> the rows written per write statement; each null when the
/// requests made no such statement.
/// </summary>
public sealed record QueryCostMeasure(int Requests, long Statements, long RowsRead, long RowsWritten, long WriteStatements, long RepeatReads)
{
    public long Reads => Statements - WriteStatements;

    public double? CacheScore => Reads == 0 ? null : 1 - (double)RepeatReads / Reads;

    public double? BatchScore => WriteStatements == 0 ? null : (double)RowsWritten / WriteStatements;
}

/// <summary>One route's cost, and whether its requests read rows far enough apart to judge whether its reads grow with them.</summary>
public sealed record QueryCostRoute(string Route, QueryCostMeasure Measure, bool GrowthJudged);

/// <summary>A tier's query cost: every route's, and the whole tier's.</summary>
public sealed record QueryCostReport(QueryCostMeasure Total, ImmutableArray<QueryCostRoute> Routes);

/// <summary>
/// The judgement of a tier's route records: the numbers, what they broke, what could not be judged,
/// and <see cref="Uncounted"/>, what is wrong with records that carry no counts.
/// </summary>
public sealed record QueryCostJudgement(QueryCostReport Report, ImmutableArray<Finding> Findings, ImmutableArray<Finding> Disclosed, string? Uncounted);

/// <summary>
/// Judges what each request of a tier cost the database, by count and never by time, so no host's
/// load can make or hide a finding. A request that re-reads fails; a route whose reads grow with the
/// rows it reads fails; a batch written row by row fails. What the records could not show is
/// disclosed, never passed: a route with no row span, a tier that wrote no batch. The lines are
/// fixed: a project declares the gate and sets none of them.
/// </summary>
public static class QueryCostJudge
{
    /// <summary>
    /// How far apart two requests' rows must be for their reads to say anything about growth: an
    /// order of magnitude, the same size of change the runner's times judge.
    /// </summary>
    public const long RowSpanFactor = 10;

    /// <summary>
    /// The least growth in reads that fails, the least an N+1 shows over the span: one parent to ten
    /// adds nine. Under it is a difference of shape, not of rows: BifrostQL costs a statement per
    /// table a document names, so one route's documents differ by a few reads at any size.
    /// </summary>
    public const long ReadGrowthFloor = RowSpanFactor - 1;

    /// <summary>
    /// Growth must also come to a read per this many rows gained: pages of 100 rows or more are a
    /// batched read, where an N+1 with fewer children per parent than this stays over the line.
    /// </summary>
    public const long RowsPerReadGrowth = 100;

    /// <summary>
    /// The rows a request must write to be judged as a batch: BifrostQL's default
    /// <c>bulk-batch-threshold</c>, under which its only path is one statement per row.
    /// </summary>
    public const long BulkWriteRows = 50;

    /// <summary>
    /// The rows a write statement must average in a batch: within an order of magnitude of one
    /// statement per row is "row by row". BifrostQL's bulk path measured 30 to 100, a loop measures 1.
    /// </summary>
    public const long MinRowsPerWrite = 10;

    /// <summary>All a project must do for a tier whose records carry no counts; its agent reads nothing of worktrack's own.</summary>
    public const string HostFix = $"count statements at the test host, and answer every response with the {RouteRecords.QueryCountsHeader} header, one JSON object of statements, rows_read, rows_written, write_statements and repeat_reads";

    public static QueryCostJudgement Judge(string tier, TierSelection selection, ImmutableArray<RouteRecord> routes)
    {
        var counted = routes.Where(r => r.Counts is not null).Select(r => new Counted(r, r.Counts!)).ToArray();
        var total = MeasureOf(counted);
        var uncounted = Uncounted(routes, counted.Length);
        var whole = selection != TierSelection.Selected;
        var empty = new QueryCostReport(total, []);
        if (routes.IsEmpty)
        {
            return whole
                ? new(empty, [new Finding(tier, $"declares query-cost but its tests wrote no route record to {TestRunner.RoutesVariable}",
                    "send the tests' requests through the adapter's RouteTimer (.NET) or routeTimer (TypeScript)")], [], null)
                : new(empty, [], [new Finding(tier, "query-cost judged nothing: the selection made no request", "run the tier whole to judge it")], null);
        }
        if (counted.Length > 0 && total.Statements == 0)
        {
            return whole
                ? new(empty, [new Finding(tier, $"declares query-cost but its {Number(total.Requests)} requests counted no statement: a counter that watches no connection reads as a cost of nothing", HostFix)], [], uncounted)
                : new(empty, [], [new Finding(tier, $"query-cost judged nothing: the selection's {Number(total.Requests)} requests counted no statement", "run the tier whole to judge it")], uncounted);
        }

        var findings = ImmutableArray.CreateBuilder<Finding>();
        var disclosed = ImmutableArray.CreateBuilder<Finding>();
        var judged = ImmutableArray.CreateBuilder<QueryCostRoute>();
        foreach (var group in counted.GroupBy(r => $"{r.Record.Method} {r.Record.Route}").OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var requests = group.ToArray();
            var measure = MeasureOf(requests);
            if (ReReads(tier, group.Key, requests, measure) is { } reReads) findings.Add(reReads);
            var (growthJudged, growth, notJudged) = Growth(tier, group.Key, requests);
            if (growth is not null) findings.Add(growth);
            if (notJudged is not null) disclosed.Add(notJudged);
            if (RowByRow(tier, group.Key, requests) is { } rowByRow) findings.Add(rowByRow);
            judged.Add(new QueryCostRoute(group.Key, measure, growthJudged));
        }
        if (counted.Length > 0 && counted.Max(r => r.Counts.RowsWritten) is var most && most < BulkWriteRows)
            disclosed.Add(new Finding(tier, $"batch writes not judged: no request wrote {Number(BulkWriteRows)} rows, the most was {Number(most)}",
                $"add a test that writes a batch of {Number(BulkWriteRows)} rows, if the app writes batches"));
        return new(new QueryCostReport(total, judged.ToImmutable()), findings.ToImmutable(), disclosed.ToImmutable(), uncounted);
    }

    private readonly record struct Counted(RouteRecord Record, QueryCounts Counts);

    private static QueryCostMeasure MeasureOf(Counted[] requests) => new(requests.Length,
        requests.Sum(r => r.Counts.Statements), requests.Sum(r => r.Counts.RowsRead), requests.Sum(r => r.Counts.RowsWritten),
        requests.Sum(r => r.Counts.WriteStatements), requests.Sum(r => r.Counts.RepeatReads));

    private static string? Uncounted(ImmutableArray<RouteRecord> routes, int counted)
    {
        if (counted == routes.Length) return null;
        var first = routes.First(r => r.Counts is null);
        return $"{Number(routes.Length - counted)} of its {Number(routes.Length)} route records carry no query counts, first {RouteRecords.FileName} line {Number(first.Line)} ({first.Method} {first.Route}): "
            + $"the test host must answer every request with its counts in the {RouteRecords.QueryCountsHeader} header";
    }

    private static Finding? ReReads(string tier, string route, Counted[] requests, QueryCostMeasure measure)
    {
        if (measure.RepeatReads == 0) return null;
        var worst = requests.MaxBy(r => r.Counts.RepeatReads);
        return new Finding(tier, string.Create(CultureInfo.InvariantCulture,
            $"{route} re-reads: {measure.RepeatReads} of its {measure.Reads} reads repeated one its request had made, most {worst.Counts.RepeatReads} in one request ({RouteRecords.FileName} line {worst.Record.Line}), read cache score {measure.CacheScore:0.00}"),
            "read it once in the request: keep what the first read returned, or ask for it once in the document");
    }

    // Reads only: a write statement per row is RowByRow's to judge, and under the bulk threshold it
    // is the one path BifrostQL has. A request that read nothing has no shape to compare with.
    private static (bool Judged, Finding? Growth, Finding? NotJudged) Growth(string tier, string route, Counted[] requests)
    {
        var reading = requests.Where(r => r.Counts.Reads > 0).ToArray();
        if (reading.Length == 0) return (false, null, null);
        var levels = reading.GroupBy(r => r.Counts.RowsRead)
            .Select(g => (Rows: g.Key, Fewest: g.MinBy(r => r.Counts.Reads), Most: g.MaxBy(r => r.Counts.Reads)))
            .OrderBy(l => l.Rows).ToArray();
        var (lowest, highest) = (levels[0].Rows, levels[^1].Rows);
        if (!Spans(lowest, highest))
        {
            return (false, null, new Finding(tier,
                $"{route} not judged for round trips: its {Number(reading.Length)} {(reading.Length == 1 ? "request" : "requests")} read {(lowest == highest ? Number(lowest) : $"{Number(lowest)} to {Number(highest)}")} rows, never {Number(RowSpanFactor)}x apart",
                $"add a test that makes the route read {Number(RowSpanFactor)} times the rows of another of its requests"));
        }

        (Counted Low, Counted High, long Grown)? worst = null;
        for (var i = 0; i < levels.Length; i++)
        {
            for (var j = i + 1; j < levels.Length; j++)
            {
                var (low, high) = (levels[i], levels[j]);
                if (!Spans(low.Rows, high.Rows)) continue;
                var grown = high.Most.Counts.Reads - low.Fewest.Counts.Reads;
                if (grown >= Math.Max(ReadGrowthFloor, (high.Rows - low.Rows) / RowsPerReadGrowth) && grown > (worst?.Grown ?? 0))
                    worst = (low.Fewest, high.Most, grown);
            }
        }
        return (true, worst is { } w ? new Finding(tier,
            $"{route} reads grow with its rows: {Number(w.Low.Counts.Reads)} reads for {Number(w.Low.Counts.RowsRead)} rows ({RouteRecords.FileName} line {Number(w.Low.Record.Line)}), {Number(w.High.Counts.Reads)} reads for {Number(w.High.Counts.RowsRead)} rows (line {Number(w.High.Record.Line)})",
            "read the children in one statement for all their parents, not one per parent") : null, null);
    }

    private static bool Spans(long low, long high) => Math.Max(1, high) / RowSpanFactor >= Math.Max(1, low);

    private static Finding? RowByRow(string tier, string route, Counted[] requests)
    {
        var offending = requests.Where(r => r.Counts.RowsWritten >= BulkWriteRows && r.Counts.RowsWritten / MinRowsPerWrite < r.Counts.WriteStatements).ToArray();
        if (offending.Length == 0) return null;
        var worst = offending.MaxBy(r => r.Counts.WriteStatements);
        return new Finding(tier, string.Create(CultureInfo.InvariantCulture,
            $"{route} writes a batch row by row: {worst.Counts.RowsWritten} rows in {worst.Counts.WriteStatements} write statements ({RouteRecords.FileName} line {worst.Record.Line}), batch score {(double)worst.Counts.RowsWritten / worst.Counts.WriteStatements:0.0}, where {BulkWriteRows} rows or more take at least {MinRowsPerWrite} rows per write statement"),
            "write the batch in one statement or a COPY");
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
