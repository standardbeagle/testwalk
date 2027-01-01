using System.Collections.Immutable;
using System.Globalization;
using Testwalk.Reports;
using Testwalk.Git;
using Testwalk.Runs;
using Testwalk.Config;

namespace Testwalk.Engine;

/// <summary>
/// One tier's numbers: tests that ran, failed and were skipped by its reports, their summed
/// durations, the rate over those durations (null when no test ran), and the tier's wall clock.
/// </summary>
public sealed record TierMeasure(int Ran, int Failed, int Skipped, TimeSpan TestTime, double? Rate, TimeSpan Wall);

/// <summary>
/// A tier's verdict: what it ran, how it met the selection, its numbers, and the check-shaped answer.
/// <see cref="FailsOnTimeAlone"/> says every finding came from a rule that judges a time (floor,
/// budget, route-p95, per-call), so the host's load could have made it; <see cref="FirstMeasure"/>
/// is the verdict a re-measure of the tier replaced. <see cref="Load"/> is the host's load over the
/// measure (null when unmeasured), and <see cref="Warnings"/> the times over their line that were
/// not findings: within the tier's tolerance, a route with too few calls for a p95, or any time
/// on a host whose load went unmeasured. <see cref="QueryCost"/> is what the tier's requests cost
/// the database, when it declares <c>query-cost</c>, and <see cref="Disclosed"/> what that judge
/// could not judge, which a pass carries so that it never reads as judged.
/// </summary>
public sealed record TierVerdict(TestTier Tier, TierSelection Selection, TierMeasure Measure, CheckResult Result)
{
    public bool FailsOnTimeAlone { get; init; }

    public TierVerdict? FirstMeasure { get; init; }

    public HostLoad? Load { get; init; }

    public ImmutableArray<string> Warnings { get; init; } = [];

    public QueryCostReport? QueryCost { get; init; }

    /// <summary>A scheduler gave it less room than it could use: how long it took is told, never held against the change.</summary>
    public bool Squeezed { get; init; }

    public ImmutableArray<Finding> Disclosed { get; init; } = [];

    /// <summary>What a <c>--reached</c> run left out of the tier; null in any other run.</summary>
    public LeftOut? LeftOut { get; init; }

    /// <summary>What of its measure's wall was that run's: nothing of this one's ran in it.</summary>
    public TimeSpan KeptWall { get; init; }

    /// <summary>The processor time of all that the tier started and that has ended; null where the system measures none.</summary>
    public TimeSpan? Processor { get; init; }

    /// <summary>The groups of its tests that mostly waited (<see cref="Drivers.WaitingGroup"/>).</summary>
    public ImmutableArray<Drivers.WaitingGroup> Waiting { get; init; } = [];

    /// <summary>How many of its tests a run that was cut short had proved: counted in its measure, not run again.</summary>
    public int Kept { get; init; }

    /// <summary>The tests that failed, as the tier's reports record them; named by its output alone when its reports did not read.</summary>
    public ImmutableArray<TestCaseResult> Failures { get; init; } = [];

    /// <summary>What a models tier's models say about the application; empty for any other tier.</summary>
    public ImmutableArray<Models.ModelVerdict> Models { get; init; } = [];
}

/// <summary>
/// Judges a tier from its reports and route records, never its console, with one exception: a race detector writes its report only
/// there, so each race that no failed test tells (<see cref="RaceReports"/>) is a failed result too, whatever the command's exit.
/// Each failed test is named, an exit that is not 0 with no failure to name, vacuous when
/// reports are declared and none ran, the floor over the tests' summed durations, the budget
/// over the wall clock, <c>route-p95</c> over each route's records, <c>per-call</c> over each
/// test's records, <c>query-cost</c> over what each record's request cost the database
/// (<see cref="QueryCostJudge"/>) and <c>bundle</c> over the gzip size of the build's output.
///
/// <para>A time's line is the design's measure of a unit of work and is never moved; what is judged
/// against it is scaled by the host's load (<see cref="HostLoad.Factor"/>: a floor divided by it,
/// a budget, route-p95 and per-call multiplied), and only a time more than the tier's tolerance
/// times its scaled line is a finding. One between the line and that is a warning: the times catch
/// a change that costs an order of magnitude or a worse algorithm, not a host's noise. On a host
/// whose load went unmeasured every time is a warning.</para> A tier given a selection that ran no test passes here: the selection's
/// tests may all live in another tier, and the run is vacuous only when no tier ran one.
///
/// <para>The join between a record and a test is exact: the record's <c>test</c> equals the
/// test's <see cref="TestCaseResult.CaseName"/>. A record naming no test of the tier's reports, or
/// a name two of them share, is unreadable rather than charged to a guess.</para>
/// </summary>
public static class TierJudge
{
    /// <summary>A report's failure text, cut to what a finding carries (the whole is in the report).</summary>
    private static string Bounded(string text) => text.Length <= 2000 ? text : text[..2000] + "…";


    /// <summary>
    /// A rate measured over less than this many seconds of summed test time is host noise, not a
    /// rate, and meets any floor (the 2-second rule DESIGN.md's runner states; a fixed rule, not policy).
    /// </summary>
    public const double FloorNoiseSeconds = 2;

    /// <summary>The tolerance of a file that declares none: an order of magnitude (DESIGN.md's runner).</summary>
    public const long DefaultTolerance = 10;

    /// <summary>
    /// The fewest calls a route's p95 is judged over. Under 20 the nearest-rank p95 is the slowest
    /// call itself (ceil(0.95 n) = n), one outlier; a route called less is only warned about, naming
    /// its slowest call and its count (a fixed rule, not policy).
    /// </summary>
    public const int RouteP95MinCalls = 20;

    /// <summary>
    /// The load factor at or over which a tier still slow on its re-measure is the host's, not the
    /// change's (<see cref="AfterRemeasure"/>): a quarter longer than an idle host's times (a fixed rule, not policy).
    /// </summary>
    public const double BusyFactor = 1.25;

    public static TierVerdict Judge(TestTier tier, TierSelection selection, ProcessOutput output, ImmutableArray<TestCaseResult> cases,
        ImmutableArray<RouteRecord> routes, BundleMeasure? bundle, TimeSpan wall, HostLoad? load, bool squeezed = false)
    {
        var failed = cases.Where(c => c.Outcome == TestOutcome.Failed).ToArray();
        var ran = cases.Where(c => c.Outcome != TestOutcome.Skipped).ToArray();
        var testTime = TimeSpan.FromTicks(ran.Sum(c => c.Duration?.Ticks ?? 0));
        double? rate = ran.Length == 0 ? null : testTime > TimeSpan.Zero ? ran.Length / testTime.TotalSeconds : double.PositiveInfinity;
        var toldRaces = failed.SelectMany(c => RaceReports.Read($"{c.Message}\n{c.Trace}")).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var races = RaceReports.Read(output.Printed).Where(r => !toldRaces.Contains(r.Name)).DistinctBy(r => r.Name).ToArray();
        // A race counts as one result that ran and failed; the times are the tests' alone.
        var measure = new TierMeasure(ran.Length + races.Length, failed.Length + races.Length, cases.Length - ran.Length, testTime, rate, wall);
        var warnings = new List<string>();
        QueryCostJudgement? queryCost = null;
        var verdict = (CheckResult result) => new TierVerdict(tier, selection, measure, result)
        {
            Load = load,
            Warnings = [.. warnings],
            QueryCost = queryCost?.Report,
            Squeezed = squeezed,
            Disclosed = queryCost?.Disclosed ?? [],
            Failures = [.. failed, .. races.Select(r => new TestCaseResult(r.Name, r.Name, TestOutcome.Failed, null, "") { Message = r.Message, Trace = r.Report })],
        };
        var times = new TimeLines(tier.Tolerance, load, warnings);
        // Findings no load can make: a failed test, a failed exit, route-p95 with no record, a query cost, a bundle over its size.
        var untimed = 0;

        if (TmanExit.Judge(output.ExitCode, output.Printed) is { } tman)
            return verdict(new CheckResult.Stopped(output.ExitCode, $"tier '{tier.Name}': {tman.Detail}"));

        var findings = new List<Finding>();
        foreach (var test in failed)
            findings.Add(new Finding(tier.Name, test.Message is { } why ? $"{test.Name} failed: {Bounded(why)}" : $"{test.Name} failed",
                IsRaceOfNoTest(test) ? $"testwalk --tier {tier.Name}"
                : tier.DeclaresSelect ? $"testwalk --tier {tier.Name} --select {Drivers.Shell.Quote(test.Name)}" : $"run tier '{tier.Name}' and read {test.File}"));
        foreach (var race in races)
            findings.Add(new Finding(tier.Name, $"{race.Name} failed: {Bounded($"{race.Message}\n{race.Report}")}",
                "guard what both sides use, with a lock or by handing it over; the report has both stacks"));
        // Beside a race it is told too: only the output can say whether the race is all that failed the command.
        if (failed.Length == 0 && output.ExitCode != 0)
            findings.Add(new Finding(tier.Name, $"failed with no failed test in its reports, {output.Cited(tier.Name)}",
                races.Length > 0 ? "the race alone fails the command; the output says whether anything else did" : "a build or load error before any test ran; the output says which"));
        untimed = findings.Count;

        if (tier.Floor is { } floor && ran.Length > 0)
        {
            var unmeasured = ran.Count(c => c.Duration is null);
            if (unmeasured > 0)
                return verdict(new CheckResult.Unreadable(
                    $"tier '{tier.Name}' declares floor {floor} but its reports give no duration for {unmeasured} of its {ran.Length} tests"));
            var scaled = floor / times.Factor;
            if (testTime.TotalSeconds >= FloorNoiseSeconds && rate < scaled
                && times.Judge(scaled / rate!.Value, new Finding(tier.Name,
                    string.Create(CultureInfo.InvariantCulture, $"{ran.Length} tests in {Seconds(testTime)} is {rate:0}/s, under its floor of {floor}/s")
                    + times.Scaled(string.Create(CultureInfo.InvariantCulture, $"{scaled:0}/s")),
                    "make the slow tests faster; the reports name each test's duration")) is { } slow)
                findings.Add(slow);
        }

        if (tier.RouteP95 is { } p95)
        {
            // A request made outside a test (a fixture's setup, a warm-up) pays the server's and the
            // test process's first calls, which JIT-compile each code path once; it is start-up, which
            // the tier's budget holds, not a route's time. per-call charges it to no test for the same reason.
            var testRoutes = routes.Where(r => r.Test is not null).ToImmutableArray();
            if (!testRoutes.IsEmpty) JudgeRouteP95(tier, testRoutes, p95, times, findings);
            // A selection may reach no test that calls the server; the whole tier reaching none is a
            // judge judging nothing, which no load makes, so a re-measure cannot change it.
            else if (selection != TierSelection.Selected)
            {
                untimed++;
                findings.Add(new Finding(tier.Name, $"declares route-p95 but its tests wrote no route record to {TestRunner.RoutesVariable} from inside a test",
                    "send the tests' requests through the adapter's RouteTimer (.NET) or routeTimer (TypeScript)"));
            }
        }
        if (tier.PerCall is { } perCall && JudgePerCall(tier, ran, cases, routes, perCall, times, findings) is { } unreadable)
            return verdict(unreadable);

        if (tier.QueryCost)
        {
            queryCost = QueryCostJudge.Judge(tier.Name, selection, routes);
            untimed += queryCost.Findings.Length;
            findings.AddRange(queryCost.Findings);
            if (queryCost.Uncounted is { } uncounted)
            {
                // Unreadable says the tier could not be judged, which would hide that it failed: an unhandled exception answers with no counts.
                if (findings.Count == 0) return verdict(new CheckResult.Unreadable($"tier '{tier.Name}': {uncounted}"));
                untimed++;
                findings.Add(new Finding(tier.Name, uncounted, QueryCostJudge.HostFix));
            }
        }

        if (tier.Bundle is { } limit && bundle is { } size && size.GzipBytes > limit.MaxBytes)
        {
            untimed++;
            findings.Add(new Finding(tier.Name,
                $"the {size.Files.Length} .js and .css files under {limit.Directory} gzip to {BundleSize.Size(size.GzipBytes)}, over its bundle of {BundleSize.Size(limit.MaxBytes)}, largest first: "
                + string.Join(", ", size.Files.Select(f => $"{f.Path} {BundleSize.Size(f.GzipBytes)}")),
                "make the bundle smaller: split it, drop or replace a large dependency"));
        }

        if (squeezed && tier.Budget is { } told && wall > told.Value * times.Factor)
            times.Warn($"took {Seconds(wall)}, over its budget of {told}; it had less room than it could use, so a warning");
        else if (tier.Budget is { } budget && budget.Value * times.Factor is var line && wall > line
            && times.Judge(wall / line, new Finding(tier.Name, $"took {Seconds(wall)}, over its budget of {budget}" + times.Scaled(Seconds(line)),
                "make the tier faster; its reports name each test's duration")) is { } over)
            findings.Add(over);

        if (findings.Count > 0) return verdict(new CheckResult.Fail([.. findings])) with { FailsOnTimeAlone = untimed == 0 };
        if (tier.Reports != TestReport.None && ran.Length == 0 && cases.Length > 0 && selection != TierSelection.Selected)
        {
            var why = cases.Where(c => c.Message is not null).GroupBy(c => c.Message!, StringComparer.Ordinal).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
            return verdict(new CheckResult.Vacuous($"tier '{tier.Name}': none of its {cases.Length} tests ran, each was skipped{(why is null ? "" : $": {Bounded(why)}")}"));
        }
        if (tier.Reports != TestReport.None && ran.Length == 0 && selection != TierSelection.Selected)
            return verdict(new CheckResult.Vacuous($"tier '{tier.Name}' exited 0 but its {tier.Reports.ToString().ToLowerInvariant()} reports name no test that ran: a command that never reached its tests, or reports written somewhere other than {{reports}}"));
        return verdict(CheckResult.Pass.Clean);
    }

    // A driver names one after its race (RaceEvents); no selection finds it, since no test is called that.
    private static bool IsRaceOfNoTest(TestCaseResult result) =>
        result.Trace is { } trace && RaceReports.Read(trace).Any(r => result.Name.EndsWith($": {r.Name}", StringComparison.Ordinal));

    // Nearest rank: the ceil(0.95 n)-th fastest of a route's n records, a time one of them took.
    private static void JudgeRouteP95(TestTier tier, ImmutableArray<RouteRecord> routes, TimeSpan limit, TimeLines times, List<Finding> findings)
    {
        var line = limit * times.Factor;
        var slow = routes.GroupBy(r => (r.Method, r.Route))
            .Select(g =>
            {
                var sorted = g.Select(r => r.Ms).Order().ToArray();
                return (Route: $"{g.Key.Method} {g.Key.Route}", Calls: sorted.Length, P95: sorted[(int)Math.Ceiling(0.95 * sorted.Length) - 1], Slowest: sorted[^1]);
            })
            .Where(r => r.P95 > line.TotalMilliseconds)
            .OrderByDescending(r => r.P95).ThenBy(r => r.Route, StringComparer.Ordinal)
            .ToArray();
        var over = new List<Finding>();
        foreach (var route in slow)
        {
            if (route.Calls < RouteP95MinCalls)
            {
                times.Warn(string.Create(CultureInfo.InvariantCulture,
                    $"{route.Route} has {route.Calls} calls, too few for a p95 (at least {RouteP95MinCalls}); its slowest took {route.Slowest:0.#} ms, over its route-p95 of {Millis(limit)}")
                    + times.Scaled(Millis(line)));
                continue;
            }
            if (times.Judge(route.P95 / line.TotalMilliseconds, new Finding(tier.Name,
                    string.Create(CultureInfo.InvariantCulture, $"{route.Route} has a p95 of {route.P95:0.#} ms over {route.Calls} calls, over its route-p95 of {Millis(limit)}")
                    + times.Scaled(Millis(line)),
                    $"make the route faster; each call's time is in {tier.Name}-{RouteRecords.FileName}. When only the first calls of a run are slow, they are start-up: send one request of each kind from a fixture before the tests, whose records no route is judged on")) is { } finding)
                over.Add(finding);
        }
        findings.AddRange(over);
    }

    // Each test that ran may take its record count (at least one) times per-call. Records made
    // outside a test (test null) are no test's.
    private static CheckResult? JudgePerCall(TestTier tier, TestCaseResult[] ran, ImmutableArray<TestCaseResult> cases,
        ImmutableArray<RouteRecord> routes, TimeSpan perCall, TimeLines times, List<Finding> findings)
    {
        var named = cases.GroupBy(c => c.CaseName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var calls = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in routes)
        {
            if (record.Test is not { } test) continue;
            if (!named.TryGetValue(test, out var tests))
                return new CheckResult.Unreadable(
                    $"tier '{tier.Name}': {RouteRecords.FileName} line {record.Line} names the test '{test}', which no test in its reports is named; a record's test must equal the report's TRX testName or JUnit name (without its classname)");
            if (tests > 1)
                return new CheckResult.Unreadable(
                    $"tier '{tier.Name}': {RouteRecords.FileName} line {record.Line} names the test '{test}', which {tests} tests in its reports are named, so its calls cannot be charged to one; give them distinct names");
            calls[test] = calls.GetValueOrDefault(test) + 1;
        }

        var unmeasured = ran.Count(c => c.Duration is null);
        if (unmeasured > 0)
            return new CheckResult.Unreadable($"tier '{tier.Name}' declares per-call but its reports give no duration for {unmeasured} of its {ran.Length} tests");
        var over = new List<Finding>();
        foreach (var test in ran)
        {
            var count = calls.GetValueOrDefault(test.CaseName);
            var limit = perCall * Math.Max(1, count);
            var line = limit * times.Factor;
            if (test.Duration is not { } took || took <= line) continue;
            if (times.Judge(took / line, new Finding(tier.Name,
                    $"{test.Name} took {Seconds(took)}, over per-call {Millis(perCall)}" + (count == 0
                        ? " (it recorded no call, and is allowed one)"
                        : $" × {count.ToString(CultureInfo.InvariantCulture)} calls = {Seconds(limit)}") + times.Scaled(Seconds(line)),
                    "make the test or the routes it calls faster; the reports name each test's duration and the route records each call's")) is { } finding)
                over.Add(finding);
        }
        findings.AddRange(over);
        return null;
    }

    /// <summary>
    /// The verdict a re-measure gives: the second measure, naming the first. A tier slow on its
    /// times alone again, measured at a load factor of <see cref="BusyFactor"/> or more on either
    /// measure, is <see cref="CheckResult.HostBusy"/>: the host's, retried when it is quieter, never
    /// charged to the change. On a quiet host its findings stand as the change's.
    /// </summary>
    public static TierVerdict AfterRemeasure(TierVerdict first, TierVerdict second)
    {
        var verdict = second with { FirstMeasure = first };
        var busiest = Math.Max(first.Load?.Factor ?? 1, second.Load?.Factor ?? 1);
        return second.FailsOnTimeAlone && busiest >= BusyFactor && second.Result is CheckResult.Fail fail
            ? verdict with { Result = new CheckResult.HostBusy(fail.Findings, string.Create(CultureInfo.InvariantCulture,
                $"tier '{second.Tier.Name}' was slow on its times alone on both measures, at load {first.Load?.Factor ?? 1:0.00} and {second.Load?.Factor ?? 1:0.00}"
                + $" (a load of {BusyFactor:0.00} or more is the host's): nothing here is the change's")) }
            : verdict;
    }

    /// <summary>
    /// A tier's time lines against the host's load: <see cref="Judge"/> keeps a time more than
    /// <c>tolerance</c> times its scaled line as a finding and turns one under that, or any on a
    /// host whose load went unmeasured, into a warning.
    /// </summary>
    internal sealed class TimeLines(long tolerance, HostLoad? load, List<string> warnings)
    {
        public double Factor { get; } = load?.Factor ?? 1;

        /// <summary><paramref name="finding"/> when <paramref name="times"/> its scaled line is past the tolerance on a measured host, else null with a warning.</summary>
        public Finding? Judge(double times, Finding finding)
        {
            if (load is null)
            {
                Warn($"{finding.Message} (load unmeasured, so a warning)");
                return null;
            }
            if (times > tolerance) return finding;
            Warn(string.Create(CultureInfo.InvariantCulture, $"{finding.Message}: {times:0.0}× its line, within its tolerance of {tolerance}×"));
            return null;
        }

        public void Warn(string warning) => warnings.Add(warning);

        /// <summary>What the line became at this load, when the load moved it.</summary>
        public string Scaled(string line) =>
            Math.Round(Factor, 2) == 1 ? "" : string.Create(CultureInfo.InvariantCulture, $" ({line} at load {Factor:0.00})");
    }

    private static string Millis(TimeSpan span) => span.TotalMilliseconds.ToString("0.#", CultureInfo.InvariantCulture) + " ms";

    /// <summary>A span as the runner prints it: seconds to two places.</summary>
    public static string Seconds(TimeSpan span) => span.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s";
}
