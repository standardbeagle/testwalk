using System.Collections.Immutable;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Testwalk.Reports;
using Testwalk.Git;
using Testwalk.Runs;
using Testwalk.Config;

namespace Testwalk.Engine;

/// <summary>
/// What one run is asked to do: the plan, the tiers chosen from it in file order, the command
/// line's selection (empty for none), the repository it runs in, the ledger directory, the
/// caller's reports directory (<c>TESTWALK_TEST_REPORTS</c>), if any, the secrets the run
/// holds before it starts (a host service's admin credentials), which the credentials scan looks
/// for beside those the run makes, this host's test services (its services file), on which the
/// run makes its database and realm, and the host's browser store
/// (<see cref="BrowserStore.PathVariable"/> for every tier), if it has one.
/// </summary>
public sealed record TestRunRequest(
    TestPlan Plan, ImmutableArray<TestTier> Tiers, ImmutableArray<string> Selection, string Repo, string LedgerDirectory, string? CallerReports,
    ImmutableArray<RunSecret> HeldSecrets = default, ImmutableArray<HostService> HostServices = default, string? BrowsersPath = null)
{
    /// <summary>Scheduling, fail-fast, the change and the history (<see cref="RunOptions"/>); the defaults run as worktrack's runner did.</summary>
    public RunOptions Options { get; init; } = RunOptions.Default;

    /// <summary>When testwalk was started, a timestamp of the runner's clock; null counts from the runner's own start.</summary>
    public long? Started { get; init; }

    /// <summary>Where each failure is told the moment it is known (<see cref="Notify.Notifier"/>).</summary>
    public Notify.Notifier Notifier { get; init; } = Notify.Notifier.None;

    /// <summary>tman on this host, when testwalk may ask it for room (<see cref="Batching.TmanCapacity"/>); null runs without it.</summary>
    public Batching.ITman? Tman { get; init; }

    /// <summary>The run's environment (<c>TMAN_RUN_ID</c> says it runs inside a tman run).</summary>
    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;

    /// <summary>Where the run is shown as checks (<see cref="Notify.CheckReporter"/>): BeagleTerm's Checks panel, or nowhere.</summary>
    public Notify.CheckReporter Checks { get; init; } = Notify.CheckReporter.None;

    /// <summary>This run's use of the host's services, whose CPU limits are asked what they held back; null in a run that uses none.</summary>
    public RunServices? Services { get; init; }

    /// <summary>
    /// Readies the host's services for the tiers it is given; null, or why it could not. Set when only a tier's driver can say whether it
    /// holds a selected test: the runner then calls it once those have listed. Null when the command has readied them before the run.
    /// </summary>
    public Func<ImmutableArray<TestTier>, CancellationToken, Task<CheckResult?>>? ReadyServices { get; init; }

    /// <summary>What each model owes the run; null judges by the plan's own tiers, with no <c>known-undriven</c> list.</summary>
    public Models.ModelDuty? Duty { get; init; }
}

/// <summary>One build: its command, its wall clock (both runs, when it ran twice) and last exit, and what it means for the run.</summary>
public sealed record BuildVerdict(PlanCommand Build, TimeSpan Wall, int ExitCode, CheckResult Result)
{
    /// <summary>What the build printed the first time, when it failed then and passed on the run again; null otherwise.</summary>
    public string? FirstFailure { get; init; }
}

/// <summary>
/// One step of the run's setup (a Playwright project's browser, the warm server's start): what it was, what its line says of it,
/// its wall clock, which is the setup's and never a tier's, and what it means for the run.
/// </summary>
public sealed record SetupVerdict(string Step, string Detail, TimeSpan Wall, CheckResult Result);

/// <summary>
/// One run of <c>testwalk</c>: ledger first, then the builds once each, then the tiers in
/// order, each with a fresh reports directory outside the worktree and the env contract, judged
/// from its reports; the first tier that does not pass (a vacuous one aside) ends the tiers. A
/// Playwright project's browser is installed, when the host's store lacks it, before the first
/// tier that names the project; the warm server starts before the first tier that needs it and
/// stops after the last. A tier that does not pass leaves its files in the checkout (<see cref="KeptReports"/>). Then
/// the reports are copied to the caller, everything the ledger names is torn down (on every way
/// out, a signal's cancel included), and whatever survived is a leak that fails the run.
/// </summary>
public sealed partial class TestRunner(TimeProvider time, TextWriter lines, ICpuPressure pressure)
{
    public const string TierVariable = "TESTWALK_TEST_TIER";
    public const string RoutesVariable = "TESTWALK_TEST_ROUTES";

    // Where a re-measured tier's first measure is kept in the run's directory; a tier's name holds no dot.
    private const string FirstMeasureSuffix = ".first-measure";

    /// <summary>How long a teardown may still take once the run is told to stop: whoever stops it kills it soon (tman after 10 s), and its ledger keeps the rest.</summary>
    private static readonly TimeSpan StoppedTeardown = TimeSpan.FromSeconds(5);

    private static CheckResult.Unreadable StoppedRun => new("the run was stopped (SIGINT or SIGTERM) before it finished; what it started is torn down");

    private static readonly SummaryJson Written = new(new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    });

    [JsonSerializable(typeof(Summary))]
    private sealed partial class SummaryJson : JsonSerializerContext;

    // Read when a tier is first ordered by it: only a driver's is.
    private Lazy<Scheduling.TestHistory> _history = new(Scheduling.TestHistory.Empty);
    private readonly List<Scheduling.TestObservation> _seen = [];
    private string _runId = "";
    private RunChecks _checks = null!;
    private KeptReports _failed = null!;
    private Notify.FailureTimes _told = null!;
    // The run's record names the statewalk its models were checked with; null in a run without any.
    private Task<string?> _statewalk = Task.FromResult<string?>(null);
    private TestSelection _selection = null!;
    // The tiers whose drivers listed no selected test.
    private readonly List<TierNotRun> _unselected = [];
    // The tiers listed before the services were up, until each runs.
    private readonly Dictionary<string, (Drivers.DriverTier Tier, Drivers.DriverListing Listing)> _listed = new(StringComparer.Ordinal);
    private bool _asksStatewalk;

    public async Task<CheckResult> RunAsync(TestRunRequest request, CancellationToken ct)
    {
        // On every way out, a throw's included: a check left open would show as running for good.
        await using var reporter = request.Checks;
        if (RunProcesses.Host.Missing() is { } missing) return new CheckResult.Missing(missing);
        _told = new(time, request.Started ?? time.GetTimestamp());
        request = request with { Notifier = request.Notifier.With(_told) };

        using var orphans = RunProcesses.Host.Adopt();
        var asked = request.Options.Asked;
        var began = time.GetUtcNow();
        await using var memory = asked is null ? null : new PeakMemory();
        var run = Ulid.NewUlid().ToString().ToLowerInvariant();
        var ledger = RunLedger.Open(request.LedgerDirectory, run, request.Repo);
        var runDirectory = Path.Combine(Path.GetTempPath(), $"testwalk-test-{run}");
        var builds = new List<BuildVerdict>();
        var setup = new List<SetupVerdict>();
        var tiers = new List<TierVerdict>();
        var values = new RunValues(request.HeldSecrets.IsDefault ? [] : request.HeldSecrets);
        values.Repo = Path.GetFullPath(request.Repo);
        _history = new(() => request.Options.HistoryPath is { } historyPath ? Scheduling.TestHistory.Load(historyPath) : Scheduling.TestHistory.Empty);
        _runId = run;
        _selection = TestSelection.Read(request.Repo, request.Selection);
        (_statewalk, _asksStatewalk) = (Task.FromResult<string?>(null), asked is not null);
        var scan = new CredentialScan(values);
        _checks = new RunChecks(reporter, ledger, scan, values.Repo, request.Selection, request.Options.Reach);
        _failed = new KeptReports(scan, values.Repo, run);
        CheckResult? interrupted = null;
        string? statewalk = null;
        ImmutableArray<string> throttled = [];
        ImmutableArray<LedgerSurvivor> survivors;
        try
        {
            ledger.Add(new LedgerDirectory(runDirectory));
            Directory.CreateDirectory(runDirectory);
            var processes = new LedgeredProcesses(ledger, request.Repo, scan, runDirectory);
            try
            {
                // Every tier was ruled out: nothing is left that a build would be for.
                if (!request.Tiers.IsEmpty && await RunBuildsAsync(request, run, processes, builds, ct)
                    && (request = await KeepSelectedAsync(request, run, runDirectory, processes, values, ct)) is { Tiers.IsEmpty: false }
                    && await ReadyServicesAsync(request, setup, ct)
                    && await ProvisionFirstAsync(request, run, ledger, processes, values, setup, ct))
                    await RunTiersAsync(request, run, runDirectory, processes, values, setup, tiers, ct);
                // Its line has just said so, and the teardown is still to come.
                if (builds.Select(b => b.Result).Concat(setup.Select(s => s.Result)).Any(r => r is CheckResult.Fail)) _told.Red(null);
            }
            // Whatever is thrown from the stop on is the stop's: who stops a run also ends its children and removes its temporary directory.
            catch (Exception e) when (ct.IsCancellationRequested)
            {
                interrupted = StoppedRun;
                if (e is not OperationCanceledException) await lines.WriteLineAsync($"testwalk: while stopping: {e.GetType().Name}: {e.Message}");
                // Before the teardown, which whoever stopped the run may not wait for.
                await SettleKeptAsync(request);
            }
            finally
            {
                foreach (var (_, listing) in _listed.Values) await listing.DisposeAsync();
            }
            // On a stop as well: nothing of the run starts a process once its teardown has begun.
            statewalk = await _statewalk;
            if (interrupted is null && request.Services?.Throttling is { } throttling) throttled = await throttling.WarningsAsync();
            if (interrupted is null && request.CallerReports is { } caller) CopyReports(tiers, runDirectory, caller);
            // Before the teardown deletes the run's directory, which holds the tiers' reports.
            if (interrupted is null) ScanFiles(scan, request.Repo, tiers, runDirectory);
        }
        finally
        {
            using var late = new CancellationTokenSource();
            await using var stopped = ct.Register(() => late.CancelAfter(StoppedTeardown));
            try
            {
                survivors = await LedgerTeardown.TearDownAsync(ledger.Record, request.HostServices.IsDefault ? [] : request.HostServices).WaitAsync(late.Token);
            }
            catch (OperationCanceledException) when (late.IsCancellationRequested)
            {
                // The processes went first; what is left waits for a service. That it is still there is the stop's doing, not the change's.
                interrupted ??= StoppedRun;
                survivors = [.. ledger.Record.Resources.Select(Awaited).OfType<string>().Select(what => new LedgerSurvivor(what))];
            }
            catch (Exception e)
            {
                // A teardown that throws never crashes the run: its ledger is kept for `testwalk reap`, and the run says so.
                survivors = [new LedgerSurvivor($"the teardown did not finish ({e.GetType().Name}: {e.Message})")];
            }
            if (survivors.IsEmpty) ledger.Delete();
        }

        if (request.Options.HistoryPath is { } path && _seen.Count > 0)
        {
            try
            {
                await Scheduling.TestHistory.RecordAsync(path, _seen, time.GetUtcNow(), CancellationToken.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await lines.WriteLineAsync($"testwalk: the test history at {path} was not written: {e.Message}");
            }
        }
        var warnings = new List<string>(throttled);
        foreach (var warning in throttled) await lines.WriteLineAsync($"testwalk: {warning}");
        var result = interrupted ?? Verdict(request, builds, setup, tiers, warnings);
        if (interrupted is null && scan.Findings() is { IsEmpty: false } leaked && result is not CheckResult.Stopped)
            result = new CheckResult.Fail([.. FindingsOf(result), .. leaked]);
        result = scan.Redact(result);
        var models = Models.ModelVerdict.Merge(tiers.SelectMany(t => t.Models));
        // A run that could not be judged stays so: what survived it (a realm on a service that has gone) is said, and is no failure of the change.
        if (!survivors.IsEmpty && result is CheckResult.Unreadable unjudged and not CheckResult.ReportUnreadable)
            result = unjudged with
            {
                Reason = $"{unjudged.Reason}; {string.Join("; ", survivors.Select(s => scan.Redact(s.What)))} is still there after the run's teardown: testwalk reap",
            };
        else if (!survivors.IsEmpty && result is not CheckResult.Stopped)
            result = new CheckResult.Fail([
                .. FindingsOf(result),
                .. survivors.Select(s => new Finding("leak", $"{scan.Redact(s.What)} is still there after the run's teardown",
                    $"testwalk reap, once it has ended; its ledger {run}.json is kept until then")),
            ]);
        if (result is CheckResult.Fail) _told.Red(null);
        result = result with { Tests = Counts(tiers, request.Options.Reach, FailuresTold(null, result)), Models = Models.ModelVerdict.Json(models) };
        var wall = TimeSpan.FromTicks(tiers.Sum(t => t.Measure.Wall.Ticks));
        foreach (var left in request.Options.Reach?.NotRun ?? []) await lines.WriteLineAsync(Line([left.Tier, "not run", left.Why]));
        await lines.WriteLineAsync(Line([$"run {run}", $"{tiers.Count} tiers", request.Options.Reach?.Line(tiers), $"wall {TierJudge.Seconds(wall)}",
            request.Plan.Budget is { } budget ? $"budget {budget}" : null, Word(result)]));
        if (!models.IsEmpty) await lines.WriteLineAsync($"models: {Models.ModelVerdict.Counts(models)}");
        var record = asked is null ? null : Record(asked, run, began, statewalk, request, tiers, wall, result, models, memory?.Bytes);
        if (record is not null && asked?.File is { } runs)
        {
            try
            {
                await Scheduling.RunHistory.AppendAsync(runs, record, CancellationToken.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await lines.WriteLineAsync($"testwalk: the run's record was not written to {runs}: {e.Message}");
            }
        }
        if (request.CallerReports is { } reports)
        {
            try
            {
                WriteSummary(reports, run, request, builds, setup, tiers, wall, result, warnings, record);
            }
            catch (Exception e) when (ct.IsCancellationRequested && e is IOException or UnauthorizedAccessException)
            {
                await lines.WriteLineAsync($"testwalk: the summary was not written to {reports}: {e.Message}");
            }
        }
        _checks.RunEnded(result, interrupted is not null);
        // A verdict on the change is the run's end; a run that was stopped, or that the host kept from one, is gone on from.
        if (request.Options.Kept is { } kept)
        {
            if (interrupted is null && result is CheckResult.Pass or CheckResult.Fail or CheckResult.Vacuous) await kept.EndedAsync();
            else await SettleKeptAsync(request);
        }
        request.Options.Status?.Ended(result, interrupted is not null);
        return result;
    }

    /// <summary>When the first and the last failure of <paramref name="tier"/> (null: of the run) were told; nulls for a green <paramref name="result"/>.</summary>
    private (double? First, double? Last) FailuresTold(string? tier, CheckResult result) =>
        result is CheckResult.Pass or CheckResult.Vacuous ? (null, null) : _told.Of(tier);

    /// <summary>What a teardown that was cut short may not have dropped, as a finding names it; null for what needs no service.</summary>
    private static string? Awaited(LedgerResource resource) => resource switch
    {
        LedgerDatabase d => $"database {d.Name} on {HostService.Host}:{d.Port}",
        LedgerRole r => $"role {r.Name} on {HostService.Host}:{r.Port}",
        LedgerRealm r => $"realm {r.Name} on {HostService.Host}:{r.Port}",
        LedgerDirectory d => Directory.Exists(d.Path) ? $"directory {d.Path}" : null,
        _ => null,
    };

    /// <summary>Which statewalk the run's models are checked with; null when it does not say within ten seconds, or the run is stopped first.</summary>
    private static async Task<string?> StatewalkVersionAsync(string run, LedgeredProcesses processes, CancellationToken ct)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await Models.ModelsTier.StatewalkVersionAsync("statewalk version", processes, new Dictionary<string, string> { [RunLedger.RunVariable] = run }, bound.Token);
        }
        catch (Exception e) when (ct.IsCancellationRequested || e is CheckToolMissingException or CheckUnreadableException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The run's line in <see cref="Scheduling.RunHistory"/>. It counts tests and names none.</summary>
    private Scheduling.RunRecord Record(Scheduling.RunAsked asked, string run, DateTimeOffset began, string? statewalk, TestRunRequest request,
        List<TierVerdict> tiers, TimeSpan wall, CheckResult result, ImmutableArray<Models.ModelVerdict> models, long? peak)
    {
        var (first, last) = FailuresTold(null, result);
        return new(Scheduling.RunHistory.Schema, began, run, asked.Commit, asked.Base, asked.Dirty, TestAdapters.Version, statewalk,
            Environment.MachineName, Environment.ProcessorCount, asked.Selection, Word(result), Math.Round(wall.TotalSeconds, 3),
            [.. tiers.Select(t => new Scheduling.TierRecord(t.Tier.Name, Word(t.Result), t.Measure.Ran, t.Measure.Ran - t.Measure.Failed, t.Measure.Failed,
                t.Measure.Skipped, _seen.Where(o => o.Tier == t.Tier.Name && o.Outcome == 'K').Select(o => o.Id).Distinct(StringComparer.Ordinal).Count(),
                Math.Round(t.Measure.TestTime.TotalSeconds, 3), Math.Round(t.Measure.Wall.TotalSeconds, 3), t.LeftOut?.Count,
                FailuresTold(t.Tier.Name, t.Result).First, FailuresTold(t.Tier.Name, t.Result).Last)
                { ProcessorSeconds = t.Processor is { } used ? Math.Round(used.TotalSeconds, 3) : null })],
            [.. asked.NotRun, .. _unselected, .. request.Tiers.Where(t => tiers.All(ran => ran.Tier.Name != t.Name)).Select(t => TierNotRun.Of(t, "the run ended before it"))],
            models.IsEmpty ? null : new(Standing(Models.ModelStanding.Driven), Standing(Models.ModelStanding.Undriven), Standing(Models.ModelStanding.Concept)),
            peak is { } bytes ? (int)Math.Ceiling(bytes / (1024.0 * 1024)) : null, first, last);

        int Standing(Models.ModelStanding standing) => models.Count(m => m.Standing == standing);
    }

    private async Task SettleKeptAsync(TestRunRequest request)
    {
        if (request.Options.Kept is not { } kept) return;
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await kept.SettleAsync(bound.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            await lines.WriteLineAsync($"testwalk: the last tests that passed were not kept: {e.Message}");
        }
    }

    /// <summary>The result line's counts: every tier's tests, and the sum; <c>kept</c> of the passed were taken over from a run that was cut short. Beside them, when the first and the last failure were told. A <c>--reached</c> run's say what it left out.</summary>
    private JsonObject Counts(IReadOnlyList<TierVerdict> tiers, Reach? reach, (double? First, double? Last) told)
    {
        static JsonObject Of(int passed, int failed, int skipped, int kept, (double? First, double? Last) told) => new()
        {
            ["passed"] = passed, ["failed"] = failed, ["skipped"] = skipped, ["kept"] = kept,
            ["firstFailureSeconds"] = told.First, ["lastFailureSeconds"] = told.Last,
        };
        var perTier = new JsonObject();
        foreach (var t in tiers) perTier[t.Tier.Name] = Of(t.Measure.Ran - t.Measure.Failed, t.Measure.Failed, t.Measure.Skipped, t.Kept,
            FailuresTold(t.Tier.Name, t.Result));
        var all = Of(tiers.Sum(t => t.Measure.Ran - t.Measure.Failed), tiers.Sum(t => t.Measure.Failed), tiers.Sum(t => t.Measure.Skipped), tiers.Sum(t => t.Kept), told);
        if (reach is not null)
        {
            foreach (var t in tiers)
                if (t.LeftOut is { } left) perTier[t.Tier.Name]![left.Models ? "leftOutModels" : "leftOutTests"] = left.Count;
            foreach (var t in reach.NotRun)
            {
                var none = Of(0, 0, 0, 0, (null, null));
                if (t.Models > 0) none["leftOutModels"] = t.Models;
                none["notRun"] = t.Why;
                perTier[t.Tier] = none;
            }
            all["leftOutTests"] = reach.TestsLeftOut(tiers);
            all["leftOutModels"] = reach.ModelsLeftOut(tiers);
            all["reached"] = reach.Json();
        }
        all["tiers"] = perTier;
        return all;
    }

    /// <summary>
    /// Each build in file order, with the run's variable and the host's browser store (so a build that installs
    /// Playwright's browsers fills the store every tier reads, under its own lock, never a user cache another
    /// project's run may hold). A build that fails is run once more on the same tree: one that passes then failed
    /// for the host, not the change (a lock another run held, a download that broke off), so the build passes and
    /// its first failure is a warning of the run. One that fails twice fails the run. tman's stop and a missing
    /// program are never run again: each already says the build could not be judged.
    /// </summary>
    private async Task<bool> RunBuildsAsync(TestRunRequest request, string run, LedgeredProcesses processes, List<BuildVerdict> builds, CancellationToken ct)
    {
        var variables = new Dictionary<string, string> { [RunLedger.RunVariable] = run };
        if (request.BrowsersPath is { } store)
        {
            variables[BrowserStore.PathVariable] = store;
            // The store is every project's: an install for one project's revision must not collect another's.
            variables[BrowserStore.SkipCollectionVariable] = "1";
        }
        if (!request.Plan.Builds.IsEmpty) _checks.BuildsStarted();
        if (!request.Plan.Builds.IsEmpty) request.Options.Status?.Working("building");
        var all = new System.Text.StringBuilder();
        foreach (var build in request.Plan.Builds)
        {
            var started = time.GetTimestamp();
            var (result, exit, printed, output) = await RunBuildAsync(build, processes, variables, ct);
            string? firstFailure = null;
            // Only a failure the output names as the host's runs again: one on the code repeats, and costs a whole build.
            if (result is CheckResult.Fail && BuildFault.HostFault(printed) is { } hostFault)
            {
                firstFailure = $"build '{Command(build)}' (line {build.Line}) failed, {printed}; it passed when run again on the same tree, so the failure was the host's ({hostFault}), not the change's";
                await lines.WriteLineAsync(Line(["build", Command(build), TierJudge.Seconds(time.GetElapsedTime(started)), "failed, running it again"]));
                (result, exit, _, output) = await RunBuildAsync(build, processes, variables, ct);
            }
            var verdict = new BuildVerdict(build, time.GetElapsedTime(started), exit, result)
            {
                FirstFailure = result is CheckResult.Pass ? firstFailure : null,
            };
            builds.Add(verdict);
            await lines.WriteLineAsync(Line(["build", Command(build), TierJudge.Seconds(verdict.Wall), Word(result),
                verdict.FirstFailure is null ? null : "on the second run"]));
            all.Append(output).Append('\n');
            if (result is CheckResult.Pass) continue;
            _checks.BuildsEnded(result, output);
            return false;
        }
        _checks.BuildsEnded(CheckResult.Pass.Clean, all.ToString());
        return true;
    }

    private async Task<(CheckResult Result, int Exit, string Cited, string Printed)> RunBuildAsync(PlanCommand build, LedgeredProcesses processes,
        Dictionary<string, string> variables, CancellationToken ct)
    {
        try
        {
            var output = await processes.RunAsync($"build '{Command(build)}'", build.Argv, variables, ct);
            var cited = output.Cited("build");
            CheckResult result = TmanExit.Judge(output.ExitCode, output.Printed) is { } tman ? new CheckResult.Stopped(output.ExitCode, $"build '{Command(build)}': {tman.Detail}")
                : output.ExitCode == 0 ? CheckResult.Pass.Clean
                : new CheckResult.Fail([new Finding("build", $"'{Command(build)}' (line {build.Line}) failed, {cited}",
                    "fix the build; no tier runs on a tree that does not build")]);
            return (result, output.ExitCode, cited, output.Printed);
        }
        catch (CheckToolMissingException e)
        {
            return (new CheckResult.Missing($"build '{Command(build)}': {e.Message}"), -1, e.Message, "");
        }
    }

    private async Task RunTiersAsync(TestRunRequest request, string run, string runDirectory, LedgeredProcesses processes,
        RunValues values, List<SetupVerdict> setup, List<TierVerdict> tiers, CancellationToken ct)
    {
        WarmServer? server = null;
        var browsers = new HashSet<string>(StringComparer.Ordinal);
        if (processes.Temps.TooLong is { } tooLong && request.Tiers.Any(t => t.Driver is not null || !t.Models.IsEmpty))
            await lines.WriteLineAsync($"testwalk: {tooLong}");
        try
        {
            for (var i = 0; i < request.Tiers.Length; i++)
            {
                var tier = request.Tiers[i];
                _checks.TierStarted(tier);
                request.Options.Status?.Working($"{tier.Name}: starting");
                if (tier.Playwright is { } project && browsers.Add(project)
                    && !await PrepareBrowserAsync(request, project, run, processes, setup, ct))
                {
                    _checks.SetupFailed(setup[^1].Result);
                    return;
                }
                if (tier.Needs.Contains(TestService.Serve) && server is null)
                {
                    server = await StartServerAsync(request.Plan, run, processes, values, setup, ct);
                    if (server is null)
                    {
                        _checks.SetupFailed(setup[^1].Result);
                        return;
                    }
                }

                var verdict = await RunTierAsync(tier, request, run, runDirectory, processes, values, request.Options.Kept, ct);
                // A time the host's load can stretch is judged on a second measure before it fails the tier.
                if (verdict.FailsOnTimeAlone && server?.Process.HasExited != true)
                {
                    await lines.WriteLineAsync(Line([TierLine(verdict), "re-measuring"]));
                    // Kept apart, not deleted: the credentials scan reads the first measure's reports too.
                    if (request.Options.Kept is { } notes) await notes.ForgetAsync(tier.Name);
                    Directory.Move(Path.Combine(runDirectory, tier.Name), Path.Combine(runDirectory, tier.Name + FirstMeasureSuffix));
                    verdict = TierJudge.AfterRemeasure(verdict, await RunTierAsync(tier, request, run, runDirectory, processes, values, null, ct));
                }
                tiers.Add(verdict);
                _checks.TierEnded(verdict);
                // Now, not at the teardown: the line names where they are, and a run stopped from here on has them.
                var kept = verdict.Result is CheckResult.Pass or CheckResult.Vacuous ? null : _failed.Keep(tier, Path.Combine(runDirectory, tier.Name), ct);
                await lines.WriteLineAsync(Line([TierLine(verdict), kept]));
                if (CoresUsed(verdict) is { } used)
                    await lines.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{verdict.Tier.Name}  used {used:0.0} of {Environment.ProcessorCount} cores"));
                if (verdict.Result is CheckResult.Fail) _told.Red(tier.Name);
                foreach (var warning in verdict.Warnings) await lines.WriteLineAsync(Line([tier.Name, "warning", warning]));
                foreach (var line in QueryCostLines(verdict)) await lines.WriteLineAsync(line);
                // Asked of the reap, not of Exited: a server that died during this tier was reaped by the time the
                // tier's own end was seen, while Exited (its group killed, its output ended) completes later on the
                // thread pool; on a loaded host that was after the next tier had started, so the run named the
                // wrong tier and ran it against a dead server.
                if (server is not null && server.Process.HasExited)
                {
                    await server.Process.Exited;
                    var exited = new CheckResult.Fail([new Finding("serve", $"the server exited during tier '{tier.Name}', {server.Process.Cited()}",
                        "the server must stay up for every tier that needs it; its output says why it stopped")]);
                    setup.Add(new SetupVerdict("serve", "exited", TimeSpan.Zero, exited));
                    _checks.TierEnded(verdict, exited);
                    await lines.WriteLineAsync(Line(["serve", $"exited during tier {tier.Name}", Word(exited)]));
                    return;
                }
                if (verdict.Result is not (CheckResult.Pass or CheckResult.Vacuous)) return;
                if (server is not null && !request.Tiers.Skip(i + 1).Any(t => t.Needs.Contains(TestService.Serve)))
                {
                    await StopServerAsync(server, ct);
                    server = null;
                }
            }
        }
        finally
        {
            // A stop by signal leaves the server to the teardown, which kills its group.
            if (server is not null && !ct.IsCancellationRequested) await StopServerAsync(server, ct);
        }
    }

    private async Task<TierVerdict> RunTierAsync(TestTier tier, TestRunRequest request, string run, string runDirectory,
        LedgeredProcesses processes, RunValues values, Scheduling.KeptResults? kept, CancellationToken ct)
    {
        var tierDirectory = Path.Combine(runDirectory, tier.Name);
        var reports = Path.Combine(tierDirectory, "reports");
        Directory.CreateDirectory(reports);
        var (argv, selection) = TierCommand.Expand(tier, WithBatchPlaceholders(values.Placeholders(reports)), request.Repo, _selection);
        var variables = TierVariables(tier, request, run, tierDirectory, values, values.Variables(tier.Needs), tier.Env);
        var stalled = pressure.SomeTotal();
        var processor = RunProcesses.Host.EndedProcessorTime();
        var started = time.GetTimestamp();
        request.Options.Status?.Working($"{tier.Name}: running");
        try
        {
            ProcessOutput output;
            if (await BuildTierAsync(tier, processes, values.Placeholders(reports), variables, ct) is { } unbuilt)
                return Unmeasured(tier, selection, time.GetElapsedTime(started), unbuilt);
            ImmutableArray<string> flakes = [];
            ImmutableArray<Models.ModelVerdict> models = [];
            var keptHere = 0;
            var leftOut = request.Options.Reach is null ? null : new LeftOut(0, Models: !tier.Models.IsEmpty);
            var keptWall = TimeSpan.Zero;
            // Waiting for a place on the machine is not the tier's own time.
            var waited = TimeSpan.Zero;
            var waitedStall = TimeSpan.Zero;
            var squeezed = false;
            ImmutableArray<Drivers.WaitingGroup> waiting = [];
            if (tier.Driver is { } driver)
            {
                var (driverTier, driverArgv) = DriverOf(tier, driver, request, run, values.Placeholders(reports), kept);
                if (_listed.Remove(tier.Name, out var early))
                    (driverTier, keptWall) = (early.Tier, early.Listing.Wall);
                var listing = early.Listing ?? await driverTier.ListAsync(processes, driverArgv, variables, request.Repo, reports, _selection, _history.Value, ct);
                var driven = await driverTier.RunAsync(listing, processes, driverArgv, variables, request.Repo, reports, ct);
                if (leftOut is not null) leftOut = leftOut with { Count = driven.LeftOut };
                selection = request.Selection.IsEmpty && driven.LeftOut == 0 ? TierSelection.None : TierSelection.Selected;
                output = driven.Output;
                flakes = driven.Flakes;
                (keptHere, keptWall, waited, waitedStall, squeezed) = (driven.Kept, keptWall + driven.KeptWall, driven.Waited, driven.WaitedStall, driven.Squeezed);
                _seen.AddRange(driven.Seen);
                waiting = driven.Waiting;
                // The infrastructure ended it and no test failed: no verdict on the change, never a pass.
                if (driven.Infrastructure is { } why && output.ExitCode == 0)
                    return Unmeasured(tier, selection, time.GetElapsedTime(started), new CheckResult.Unreadable($"tier '{tier.Name}': {why}"));
            }
            else if (!tier.Models.IsEmpty)
            {
                if (leftOut is not null) leftOut = leftOut with { Count = ReachedMode.ModelsIn(request.Plan.Tiers.Single(t => t.Name == tier.Name)) - ReachedMode.ModelsIn(tier) };
                selection = request.Selection.IsEmpty && leftOut is null or { Count: 0 } ? TierSelection.None : TierSelection.Selected;
                var placeholders = WithBatchPlaceholders(values.Placeholders(reports));
                var resolved = tier with { Models = [.. tier.Models.Select(m => m with { Args = [.. m.Args.Select(a => TierCommand.Replace(a, placeholders))] })] };
                // Asked beside the checks, once the tier's builds, which may bring a statewalk, are done.
                if (_asksStatewalk && tier.Models.Any(m => m.Tool == Models.ModelCheck.Statewalk))
                    (_asksStatewalk, _statewalk) = (false, StatewalkVersionAsync(run, processes, ct));
                var modelled = await new Models.ModelsTier(resolved, request.Notifier, lines, run, request.Options.Slots, request.Tman,
                        request.Environment, pressure)
                    {
                        Progress = Progress(request, tier, "model checks"),
                        Duty = request.Duty ?? new Models.ModelDuty(request.Plan.Tiers, Models.KnownUndriven.None, request.Repo),
                    }
                    .RunAsync(processes, variables, reports, request.Selection, Environment.GetEnvironmentVariable, ct, request.Repo);
                output = modelled.Output;
                (waited, waitedStall, squeezed) = (modelled.Waited, modelled.WaitedStall, modelled.Squeezed);
                _seen.AddRange(modelled.Seen);
                models = modelled.Models;
            }
            else
                output = await processes.RunAsync($"tier '{tier.Name}'", argv, variables, ct);
            if (tier.Driver is null && output.ExitCode != 0 && TmanExit.Judge(output.ExitCode, output.Printed) is null
                && await ServiceSetup.GoneAsync(request.Plan, tier, request.HostServices, ct) is { } gone)
                return Unmeasured(tier, selection, time.GetElapsedTime(started), new CheckResult.Unreadable($"tier '{tier.Name}' failed and {gone}"));
            var ran = time.GetElapsedTime(started) - waited;
            if (ran < TimeSpan.Zero) ran = TimeSpan.Zero;
            var wall = ran + keptWall;
            // The load on what ran here: a wait's stall over the run's time alone would excuse any time.
            var load = HostLoad.Over(stalled + waitedStall, pressure.SomeTotal(), ran);
            ImmutableArray<TestCaseResult> cases = [];
            try
            {
                if (tier.Reports != TestReport.None) cases = TestReports.Read(tier.Reports, reports);
            }
            catch (TestReportUnreadableException e)
            {
                return Unparsed(tier, selection, output, wall, e.Message);
            }
            var routes = tier.RouteP95 is null && tier.PerCall is null && !tier.QueryCost ? [] : RouteRecords.Read(variables[RoutesVariable]);
            // A tier that failed is judged by its failures; its bundle is judged on the run that passes.
            var bundle = tier.Bundle is { } limit && output.ExitCode == 0 ? BundleSize.Measure(request.Repo, limit) : null;
            var judged = TierJudge.Judge(tier, selection, output, cases, routes, bundle, wall, load, squeezed) with
            {
                Models = models, Kept = keptHere, KeptWall = keptWall, LeftOut = leftOut, Waiting = waiting,
                Processor = RunProcesses.Host.EndedProcessorTime() - processor,
            };
            if (tier.Driver is null && tier.Models.IsEmpty) await ObserveAsync(tier, cases, request, ct);
            if (keptHere > 0)
                judged = judged with
                {
                    Disclosed = [.. judged.Disclosed, new Finding(tier.Name, $"{keptHere} of its tests passed in a run of the same inputs that was cut short, and were not run again",
                        "run without --resume to run every test")],
                };
            return flakes.IsEmpty ? judged : judged with
            {
                Disclosed = [.. judged.Disclosed, .. flakes.Select(f => new Finding(tier.Name, $"{f} is flaky: it failed, then passed run alone",
                    "find what makes it depend on order or timing; testwalk retries it alone until then"))],
            };
        }
        catch (CheckToolMissingException e)
        {
            return Unmeasured(tier, selection, time.GetElapsedTime(started), new CheckResult.Missing($"tier '{tier.Name}': {e.Message}"));
        }
        // A driver that died of the stop is no fault of its own.
        catch (CheckUnreadableException e) when (!ct.IsCancellationRequested)
        {
            return Unmeasured(tier, selection, time.GetElapsedTime(started), new CheckResult.Unreadable($"tier '{tier.Name}': {e.Message}"));
        }
    }

    private static Action<int, int>? Progress(TestRunRequest request, TestTier tier, string what) => request.Options.Status is { } status
        ? (finished, total) => status.Working($"{tier.Name}: {finished} of {total} {what}", total == 0 ? null : (int)(100L * finished / total))
        : null;

    /// <summary>What every process of the tier gets: the run's contract, the variables of its <paramref name="services"/>, and its own <paramref name="env"/>.</summary>
    private static Dictionary<string, string> TierVariables(TestTier tier, TestRunRequest request, string run, string tierDirectory, RunValues values,
        IReadOnlyDictionary<string, string> services, IEnumerable<KeyValuePair<string, string>> env)
    {
        var reports = Path.Combine(tierDirectory, "reports");
        var variables = new Dictionary<string, string>(services, StringComparer.Ordinal)
        {
            [RunLedger.RunVariable] = run,
            [TierVariable] = tier.Name,
            [TestRun.ReportsVariable] = reports,
            [RoutesVariable] = Path.Combine(tierDirectory, RouteRecords.FileName),
        };
        if (request.BrowsersPath is { } store) variables[BrowserStore.PathVariable] = store;
        // A batch's own placeholders stay as written here; each batch fills them for its processes (Batching.BatchPlace).
        foreach (var (name, value) in env) variables[name] = TierCommand.Replace(value, WithBatchPlaceholders(values.Placeholders(reports)));
        return variables;
    }

    /// <summary>The tier's driver ready to list and run, and the argv that starts it.</summary>
    private (Drivers.DriverTier Tier, ImmutableArray<string> Argv) DriverOf(TestTier tier, Drivers.TierDriver driver, TestRunRequest request, string run,
        IReadOnlyDictionary<string, string> placeholders, Scheduling.KeptResults? kept)
    {
        var filled = WithBatchPlaceholders(placeholders);
        var resolved = driver with { Args = [.. driver.Args.Select(a => TierCommand.Replace(a, filled))] };
        // A batch's silence and the drain's window are real time, never the runner's (a test's fake clock).
        return (new Drivers.DriverTier(tier, resolved, request.Options, request.Notifier, lines, run, null, request.Tman, request.Environment, pressure)
        {
            // A tier judged by the requests its tests made needs every test's requests, which are not kept.
            Kept = tier.RouteP95 is null && tier.PerCall is null && !tier.QueryCost ? kept : null,
            Progress = Progress(request, tier, "tests"),
            ServiceGone = stop => ServiceSetup.GoneAsync(request.Plan, tier, request.HostServices, stop),
        }, DriverArgv(resolved, request.Options));
    }

    /// <summary>
    /// The request less the tiers whose driver lists no selected test, when that is not yet known and decides what starts
    /// (<see cref="TestRunRequest.ReadyServices"/>). A tier is built and lists here without its services' values; one that cannot stays, and says why
    /// in its turn. A listing is kept for that turn where each batch gets a driver of its own; any other driver lists again, with the services up,
    /// since it may hold on to what it saw.
    /// </summary>
    private async Task<TestRunRequest> KeepSelectedAsync(TestRunRequest request, string run, string runDirectory, LedgeredProcesses processes,
        RunValues values, CancellationToken ct)
    {
        if (request.ReadyServices is null) return request;
        var left = new List<TestTier>();
        foreach (var tier in request.Tiers)
        {
            request.Options.Status?.Working($"{tier.Name}: listing");
            if (!tier.ListsBeforeServices || await ListEarlyAsync(tier) != 0) left.Add(tier);
            else
            {
                await lines.WriteLineAsync(Line([tier.Name, "not run", TestSelection.NoTest]));
                _unselected.Add(TierNotRun.Of(tier, TestSelection.NoTest));
            }
        }
        return request with { Tiers = [.. left] };

        // How many of its tests are selected; null when its driver cannot say without the services.
        async Task<int?> ListEarlyAsync(TestTier tier)
        {
            static bool Free(string arg) => !TestPlanFile.ServicesNamedBy(arg).Any();
            if (!tier.Driver!.Args.Concat(tier.Builds.SelectMany(b => b.Argv)).All(Free)) return null;
            var tierDirectory = Path.Combine(runDirectory, tier.Name);
            var reports = Path.Combine(tierDirectory, "reports");
            Directory.CreateDirectory(reports);
            var variables = TierVariables(tier, request, run, tierDirectory, values, ImmutableDictionary<string, string>.Empty, tier.Env.Where(e => Free(e.Value)));
            try
            {
                if (await BuildTierAsync(tier, processes, values.Placeholders(reports), variables, ct) is not null) return null;
                var (driverTier, argv) = DriverOf(tier, tier.Driver, request, run, values.Placeholders(reports), request.Options.Kept);
                var listing = await driverTier.ListAsync(processes, argv, variables, request.Repo, reports, _selection, _history.Value, ct);
                if (listing.Chosen > 0 && listing.Hello.Can("parallel")) _listed[tier.Name] = (driverTier, listing);
                else await listing.DisposeAsync();
                return listing.Chosen;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is CheckToolMissingException or CheckUnreadableException)
            {
                return null;
            }
        }
    }

    /// <summary>Readies the host's services for the tiers that are left, where that waited for them; false when it could not.</summary>
    private async Task<bool> ReadyServicesAsync(TestRunRequest request, List<SetupVerdict> setup, CancellationToken ct)
    {
        if (request.ReadyServices is not { } ready || await ready(request.Tiers, ct) is not { } failed) return true;
        _checks.TierStarted(request.Tiers[0]);
        setup.Add(new SetupVerdict("services", "not ready", TimeSpan.Zero, failed));
        _checks.SetupFailed(failed);
        await lines.WriteLineAsync(Line(["services", "not ready", Word(failed)]));
        return false;
    }

    /// <summary>The tier's own builds, only when it runs: <c>--tier unit</c> never builds what <c>models</c> needs. Null when each exited 0, else what the first that did not means.</summary>
    private static async Task<CheckResult?> BuildTierAsync(TestTier tier, LedgeredProcesses processes, IReadOnlyDictionary<string, string> placeholders,
        IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        foreach (var build in tier.Builds)
        {
            var argv = build.Argv.Select(a => TierCommand.Replace(a, placeholders)).ToImmutableArray();
            var built = await processes.RunAsync($"tier '{tier.Name}' build '{Command(build)}'", argv, variables, ct);
            if (built.ExitCode == 0) continue;
            if (TmanExit.Judge(built.ExitCode, built.Printed) is { } tman) return new CheckResult.Stopped(built.ExitCode, $"tier '{tier.Name}': {tman.Detail}");
            return new CheckResult.Fail([new Finding(tier.Name,
                $"its build '{Command(build)}' (line {build.Line}) failed, exit {built.ExitCode}: {built.Cited(tier.Name)}",
                "fix the build; the tier does not run on a tree that does not build")]);
        }
        return null;
    }

    /// <summary>
    /// Installs the headless shell <paramref name="project"/> pins into the host's store, unless the
    /// store holds it whole; false when it is not there afterwards, its verdict added either way. A
    /// host with no store (no HOME) has nowhere to keep one, which is missing.
    /// </summary>
    private async Task<bool> PrepareBrowserAsync(TestRunRequest request, string project, string run, LedgeredProcesses processes,
        List<SetupVerdict> setup, CancellationToken ct)
    {
        var command = string.Join(' ', PlaywrightBrowsers.InstallCommand(project));
        var started = time.GetTimestamp();
        var detail = $"{BrowserStore.Shell} for {project}";
        CheckResult result;
        try
        {
            var store = request.BrowsersPath
                ?? throw new CheckToolMissingException($"this host has no browser store ({BrowserStore.PathVariable}); set HOME");
            var pin = PlaywrightBrowsers.Read(request.Repo, project);
            detail = $"{BrowserStore.Shell} {pin.Revision} (playwright {pin.Version})";
            if (BrowserStore.Installed(store, pin.Revision))
            {
                result = CheckResult.Pass.Clean;
                detail += " present";
            }
            else
            {
                var output = await processes.RunAsync("browsers", PlaywrightBrowsers.InstallCommand(project), new Dictionary<string, string>
                {
                    [RunLedger.RunVariable] = run,
                    [BrowserStore.PathVariable] = store,
                    [BrowserStore.SkipCollectionVariable] = "1",
                }, ct);
                result = TmanExit.Judge(output.ExitCode, output.Printed) is { } tman ? new CheckResult.Stopped(output.ExitCode, $"browsers '{command}': {tman.Detail}")
                    : output.ExitCode != 0 ? new CheckResult.Missing($"browsers: '{command}' failed, {output.Cited("browsers")}")
                    : !BrowserStore.Installed(store, pin.Revision) ? new CheckResult.Missing($"browsers: '{command}' exited 0 but {store} holds no whole {BrowserStore.Shell} {pin.Revision}")
                    : CheckResult.Pass.Clean;
                if (result is CheckResult.Pass) detail += " installed";
            }
        }
        catch (CheckToolMissingException e)
        {
            result = new CheckResult.Missing($"browsers for {project}: {e.Message}");
        }
        catch (CheckUnreadableException e)
        {
            result = new CheckResult.Unreadable($"browsers for {project}: {e.Message}");
        }
        var wall = time.GetElapsedTime(started);
        setup.Add(new SetupVerdict("browsers", detail, wall, result));
        await lines.WriteLineAsync(Line(["browsers", detail, TierJudge.Seconds(wall), Word(result)]));
        return result is CheckResult.Pass;
    }

    /// <summary>
    /// Starts the warm server within what is left of the setup budget (the file reader requires one
    /// beside <c>serve</c>); null when it did not become ready, its verdict added either way.
    /// </summary>
    private async Task<WarmServer?> StartServerAsync(TestPlan plan, string run, LedgeredProcesses processes, RunValues values,
        List<SetupVerdict> setup, CancellationToken ct)
    {
        var serve = plan.Serve ?? throw new InvalidOperationException("a tier needs serve, which the file reader admitted without a serve node");
        var budget = plan.SetupBudget ?? throw new InvalidOperationException("serve has no setup-budget, which the file reader requires");
        var spent = TimeSpan.FromTicks(setup.Sum(s => s.Wall.Ticks));
        var deadline = time.GetUtcNow() + (budget.Value - spent);
        var started = time.GetTimestamp();
        ServeStart start;
        try
        {
            start = await WarmServer.StartAsync(serve, values, processes, run, time, deadline, budget, ct);
        }
        catch (CheckToolMissingException e)
        {
            start = new ServeStart(null, new CheckResult.Missing($"serve '{WarmServer.Command(serve)}': {e.Message}"));
        }
        catch (CheckUnreadableException e)
        {
            start = new ServeStart(null, new CheckResult.Unreadable($"serve '{WarmServer.Command(serve)}': {e.Message}"));
        }
        var wall = time.GetElapsedTime(started);
        setup.Add(new SetupVerdict("serve", start.Server?.Url ?? WarmServer.Command(serve), wall, start.Result));
        await lines.WriteLineAsync(Line(["serve", WarmServer.Command(serve), start.Server is { } up ? $"ready {up.Url}" : null,
            TierJudge.Seconds(wall), Word(start.Result)]));
        return start.Server;
    }

    /// <summary><see cref="ProvisionAsync"/> as the first tier's setup, which its check in BeagleTerm covers.</summary>
    private async Task<bool> ProvisionFirstAsync(TestRunRequest request, string run, RunLedger ledger, LedgeredProcesses processes, RunValues values,
        List<SetupVerdict> setup, CancellationToken ct)
    {
        if (!request.Tiers.IsEmpty) _checks.TierStarted(request.Tiers[0]);
        if (await ProvisionAsync(request, run, ledger, processes, values, setup, ct)) return true;
        _checks.SetupFailed(setup[^1].Result);
        return false;
    }

    /// <summary>The run's database and realm (<see cref="ServiceSetup"/>), as one setup step; false when they could not be made.</summary>
    private async Task<bool> ProvisionAsync(TestRunRequest request, string run, RunLedger ledger, LedgeredProcesses processes, RunValues values,
        List<SetupVerdict> setup, CancellationToken ct)
    {
        if (await ServiceSetup.ProvisionAsync(request, run, ledger, processes, values, time, ct) is not { } verdict) return true;
        setup.Add(verdict);
        await lines.WriteLineAsync(Line([verdict.Step, verdict.Detail, TierJudge.Seconds(verdict.Wall), Word(verdict.Result)]));
        return verdict.Result is CheckResult.Pass;
    }

    private async Task StopServerAsync(WarmServer server, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var killed = await server.StopAsync(time, ct);
        await lines.WriteLineAsync(Line(["serve", killed ? "killed after its stop-grace" : "stopped", TierJudge.Seconds(time.GetElapsedTime(started))]));
    }

    /// <summary>
    /// A tier run whole: its results, read from its reports once it ended, are remembered for scheduling, and
    /// each failure is told now (the soonest a tier with no driver can tell it).
    /// </summary>
    private async Task ObserveAsync(TestTier tier, ImmutableArray<TestCaseResult> cases, TestRunRequest request, CancellationToken ct)
    {
        foreach (var c in cases)
        {
            var outcome = c.Outcome switch { TestOutcome.Passed => 'P', TestOutcome.Failed => 'F', _ => 'S' };
            _seen.Add(new Scheduling.TestObservation(tier.Name, c.Name, null, outcome, c.Duration?.TotalSeconds));
            if (c.Outcome != TestOutcome.Failed) continue;
            var repro = tier.DeclaresSelect ? request.Options.ReproFor(tier.Name, c.Name) : ["testwalk", "--tier", tier.Name];
            await request.Notifier.PublishAsync(new Notify.TestEvent("fail", _runId, tier.Name, c.Name, c.CaseName, null, c.Duration?.TotalSeconds,
                $"failed (from {c.File})", Drivers.Shell.Join(repro), repro), ct);
        }
    }

    // The placeholders with a batch's own standing for themselves, for the batch to fill.
    private static Dictionary<string, string> WithBatchPlaceholders(IReadOnlyDictionary<string, string> placeholders)
    {
        var values = new Dictionary<string, string>(placeholders, StringComparer.Ordinal);
        foreach (var name in Batching.BatchPlace.Placeholders) values[name] = "{" + name + "}";
        return values;
    }

    /// <summary>The argv a driver tier starts: a built-in through testwalk itself, any other as the file names it; placeholders replaced.</summary>
    private static ImmutableArray<string> DriverArgv(Drivers.TierDriver driver, RunOptions options) =>
        driver.Builtin is { } builtin ? [.. options.SelfCommand, "driver", builtin] : driver.Args;

    private static TierVerdict Unmeasured(TestTier tier, TierSelection selection, TimeSpan wall, CheckResult result) =>
        new(tier, selection, new TierMeasure(0, 0, 0, TimeSpan.Zero, null, wall), result);

    /// <summary>
    /// A tier whose reports did not read, even cleaned of what XML 1.0 forbids: its exit is the
    /// verdict. Non-zero is a red tier, charged with the end of its output and the tests that output
    /// names as failed (<see cref="FailedInOutput"/>); 0 says nothing about whether its tests ran, so
    /// it is <see cref="CheckResult.ReportUnreadable"/>, worktrack's, never a pass. Nothing is measured.
    /// </summary>
    private static TierVerdict Unparsed(TestTier tier, TierSelection selection, ProcessOutput output, TimeSpan wall, string why)
    {
        if (TmanExit.Judge(output.ExitCode, output.Printed) is { } tman)
            return Unmeasured(tier, selection, wall, new CheckResult.Stopped(output.ExitCode, $"tier '{tier.Name}': {tman.Detail}"));
        if (output.ExitCode == 0)
            return Unmeasured(tier, selection, wall, new CheckResult.ReportUnreadable(
                $"tier '{tier.Name}' exited 0 but its reports could not be read ({why}), so nothing says its tests ran"));
        var named = FailedInOutput.Names(output.Printed);
        return Unmeasured(tier, selection, wall, new CheckResult.Fail([
            new Finding(tier.Name, $"failed, and its reports could not be read ({why}), so its exit is the verdict"
                + (named.IsEmpty ? "" : $"; its output names {named.Length} failed test(s), listed apart") + $", {output.Cited(tier.Name)}",
                "make the failing tests pass; the output says which"),
            .. named.Select(name => new Finding(tier.Name, $"{name} failed (by its output)",
                tier.DeclaresSelect ? $"testwalk --tier {tier.Name} --select {Drivers.Shell.Quote(name)}" : $"run tier '{tier.Name}'")),
        ])) with { Failures = [.. named.Select(name => new TestCaseResult(name, name, TestOutcome.Failed, null, ""))] };
    }

    /// <summary>
    /// The run's answer from its builds and tiers: tman's stop, a missing tool, or an unreadable
    /// report first (each says the run could not be judged); then every finding, the run's own
    /// budget included (judged as a tier's is, against the tiers' load together and the file's
    /// tolerance, its warnings added to <paramref name="warnings"/>); then a tier the host was too
    /// busy to judge; then vacuous (a tier that ran nothing, or a selection no tier ran a test of).
    /// A pass discloses each tier that ran whole for a selection, and what each
    /// tier's query cost could not judge, and what <c>--reached</c> left out.
    /// </summary>
    private static CheckResult Verdict(TestRunRequest request, List<BuildVerdict> builds, List<SetupVerdict> setup, List<TierVerdict> tiers,
        List<string> warnings)
    {
        warnings.AddRange(builds.Where(b => b.FirstFailure is not null).Select(b => b.FirstFailure!));
        var results = builds.Select(b => b.Result).Concat(setup.Select(s => s.Result)).Concat(tiers.Select(t => t.Result)).ToArray();
        if (results.OfType<CheckResult.Stopped>().FirstOrDefault() is { } stopped) return stopped;
        if (results.OfType<CheckResult.Missing>().FirstOrDefault() is { } missing) return missing;
        if (results.OfType<CheckResult.Unreadable>().FirstOrDefault() is { } unreadable) return unreadable;

        var findings = results.OfType<CheckResult.Fail>().SelectMany(f => f.Findings).ToList();
        var busy = results.OfType<CheckResult.HostBusy>().FirstOrDefault();
        var wall = TimeSpan.FromTicks(tiers.Sum(t => t.Measure.Wall.Ticks));
        var times = new TierJudge.TimeLines(request.Plan.Tolerance, LoadOver(tiers), warnings);
        if (tiers.Any(t => t.Squeezed) && request.Plan.Budget is { } told && wall > told.Value * times.Factor)
            times.Warn($"the tiers took {TierJudge.Seconds(wall)} together, over the run's budget of {told}; one had less room than it could use, so a warning");
        else if (request.Plan.Budget is { } budget && budget.Value * times.Factor is var line && wall > line
            && times.Judge(wall / line, new Finding("budget", $"the tiers took {TierJudge.Seconds(wall)} together, over the run's budget of {budget}" + times.Scaled(TierJudge.Seconds(line)),
                "make the slowest tier faster; each tier's line gives its wall clock")) is { } over)
            findings.Add(over);
        // A setup step that failed has said why; the budget is judged only over a setup that worked.
        var setupWall = TimeSpan.FromTicks(setup.Sum(s => s.Wall.Ticks));
        if (request.Plan.SetupBudget is { } setupBudget && setupWall > setupBudget.Value && setup.All(s => s.Result is CheckResult.Pass))
            findings.Add(new Finding("setup-budget", $"setup took {TierJudge.Seconds(setupWall)}, over its setup-budget of {setupBudget}",
                "make the slowest setup step faster; each one's line gives its wall clock"));
        if (findings.Count > 0) return new CheckResult.Fail([.. findings, .. busy?.Findings ?? []]);
        if (busy is not null) return busy;

        if (tiers.Select(t => t.Result).OfType<CheckResult.Vacuous>().ToArray() is { Length: > 0 } vacuous)
            return new CheckResult.Vacuous(string.Join("; ", vacuous.Select(v => v.Reason)));
        if (!request.Selection.IsEmpty && (tiers.Count == 0 || tiers.Any(t => t.Tier.Reports != TestReport.None)) && tiers.Sum(t => t.Measure.Ran) == 0)
            return new CheckResult.Vacuous($"the selection {string.Join(' ', request.Selection)} ran no test in any tier");

        return new CheckResult.Pass([.. tiers.Where(t => t.Selection == TierSelection.Whole).Select(t =>
            t.Tier.Runner is { } runner
                ? new Finding(t.Tier.Name, $"ran whole for the selection: {runner.Name} cannot be kept to what it selects here",
                    "a selected file names no test testwalk can read, or the filters are longer than a command line; select its tests by name")
                : new Finding(t.Tier.Name, "declares no select, so it ran whole for the selection",
                    "add `runner` and `tests`, or `select` (and `select-join` for a runner that reads one filter), to run only the selected tests")),
            .. tiers.SelectMany(t => t.Disclosed),
            .. request.Options.Reach?.Disclose(tiers) ?? []]);
    }

    /// <summary>The host's load over every tier together, their stalls weighted by their walls; unmeasured when any tier's was.</summary>
    private static HostLoad? LoadOver(List<TierVerdict> tiers)
    {
        if (tiers.Count == 0 || tiers.Any(t => t.Load is null)) return null;
        var wall = tiers.Sum(t => t.Measure.Wall.TotalSeconds);
        var stall = wall <= 0 ? 0 : tiers.Sum(t => t.Load!.Stall * t.Measure.Wall.TotalSeconds) / wall;
        return new HostLoad(stall, 1 / (1 - stall));
    }

    private static ImmutableArray<Finding> FindingsOf(CheckResult result) => result switch
    {
        CheckResult.Fail f => f.Findings,
        CheckResult.HostBusy b => b.Findings,
        _ => [],
    };

    // Each tier's report files, prefixed with its name, so the caller's TestRun counts and names them unchanged.
    private static void CopyReports(List<TierVerdict> tiers, string runDirectory, string caller)
    {
        Directory.CreateDirectory(caller);
        foreach (var verdict in tiers)
        {
            var routes = Path.Combine(runDirectory, verdict.Tier.Name, RouteRecords.FileName);
            if (File.Exists(routes)) File.Copy(routes, Path.Combine(caller, $"{verdict.Tier.Name}-{RouteRecords.FileName}"), overwrite: true);
            if (verdict.Tier.Reports == TestReport.None) continue;
            var reports = Path.Combine(runDirectory, verdict.Tier.Name, "reports");
            if (verdict.Tier.Reports == TestReport.Junit)
            {
                foreach (var file in Directory.GetFiles(reports, TestReports.Pattern(TestReport.Junit), SearchOption.TopDirectoryOnly))
                    File.Copy(file, Path.Combine(caller, $"{verdict.Tier.Name}-{Path.GetFileName(file)}"), overwrite: true);
                // A models tier's records beside its results: statewalk's coverage, kw's verify and diff reports.
                if (!verdict.Tier.Models.IsEmpty)
                    foreach (var pattern in (string[])["statewalk-coverage-*.json", "kw-verify-*.json", "kw-diff-*.json"])
                        foreach (var file in Directory.GetFiles(reports, pattern, SearchOption.TopDirectoryOnly))
                            File.Copy(file, Path.Combine(caller, $"{verdict.Tier.Name}-{Path.GetFileName(file)}"), overwrite: true);
                continue;
            }
            // The caller counts one format (the tests check and a land's gates read JUnit), so a TRX
            // tier's tests reach it as JUnit, each named as its TRX names it. A tier whose reports did
            // not read is already judged unreadable, and has nothing to hand on.
            ImmutableArray<TestCaseResult> cases;
            try
            {
                cases = TestReports.Read(TestReport.Trx, reports);
            }
            catch (CheckUnreadableException)
            {
                continue;
            }
            WriteJunit(Path.Combine(caller, $"{verdict.Tier.Name}-{TrxAsJunitFile}"), verdict.Tier.Name, cases);
        }
    }

    /// <summary>The caller's file that holds a TRX tier's tests as JUnit, after its tier's name.</summary>
    public const string TrxAsJunitFile = "trx.xml";

    private static void WriteJunit(string path, string suite, ImmutableArray<TestCaseResult> cases) =>
        new XDocument(new XElement("testsuites", new XElement("testsuite", new XAttribute("name", suite), new XAttribute("tests", cases.Length),
            cases.Select(c => new XElement("testcase", new XAttribute("name", c.Name),
                c.Duration is { } d ? new XAttribute("time", d.TotalSeconds.ToString("0.0######", CultureInfo.InvariantCulture)) : null,
                c.Outcome switch
                {
                    TestOutcome.Failed => new XElement("failure"),
                    TestOutcome.Skipped => new XElement("skipped"),
                    _ => null,
                }))))).Save(path);

    // What the run wrote to files: each tier's reports and route records, and tman's logs at the
    // top of the repository's .tman/ (the console of the command that ran this one). Processes'
    // outputs were scanned as each ended (LedgeredProcesses).
    private static void ScanFiles(CredentialScan scan, string repo, List<TierVerdict> tiers, string runDirectory)
    {
        foreach (var verdict in tiers)
        {
            var tier = verdict.Tier.Name;
            scan.FilesIn(Path.Combine(runDirectory, tier, "reports"), "*", file => $"{file} in tier '{tier}''s reports");
            scan.File($"{RouteRecords.FileName} of tier '{tier}'", Path.Combine(runDirectory, tier, RouteRecords.FileName));
            if (verdict.FirstMeasure is null) continue;
            var first = Path.Combine(runDirectory, tier + FirstMeasureSuffix);
            scan.FilesIn(Path.Combine(first, "reports"), "*", file => $"{file} in tier '{tier}''s first measure's reports");
            scan.File($"{RouteRecords.FileName} of tier '{tier}''s first measure", Path.Combine(first, RouteRecords.FileName));
        }
        scan.FilesIn(Path.Combine(repo, ".tman"), "*.log", file => $".tman/{file}");
    }

    private void WriteSummary(string caller, string run, TestRunRequest request, List<BuildVerdict> builds, List<SetupVerdict> setup,
        List<TierVerdict> tiers, TimeSpan wall, CheckResult result, List<string> warnings, Scheduling.RunRecord? record)
    {
        Directory.CreateDirectory(caller);
        var told = FailuresTold(null, result);
        var summary = new Summary(run, Word(result), Math.Round(wall.TotalSeconds, 3), told.First, told.Last, request.Plan.Budget?.ToString(),
            [.. builds.Select(b => new BuildSummary(Command(b.Build), Math.Round(b.Wall.TotalSeconds, 3), b.ExitCode, Word(b.Result)))],
            Math.Round(setup.Sum(s => s.Wall.TotalSeconds), 3), request.Plan.SetupBudget?.ToString(),
            [.. setup.Select(s => new SetupSummary(s.Step, s.Detail, Math.Round(s.Wall.TotalSeconds, 3), Word(s.Result)))],
            [.. tiers.Select(t => new TierSummary(t.Tier.Name, Word(t.Result), t.Selection.ToString().ToLowerInvariant(),
                t.Measure.Ran, t.Measure.Failed, t.Measure.Skipped, t.Kept, Math.Round(t.Measure.TestTime.TotalSeconds, 3),
                t.Measure.Rate is { } r && double.IsFinite(r) ? Math.Round(r, 1) : null, t.Tier.Floor,
                Math.Round(t.Measure.Wall.TotalSeconds, 3), FailuresTold(t.Tier.Name, t.Result).First, FailuresTold(t.Tier.Name, t.Result).Last,
                t.Tier.Budget?.ToString(), LoadSummary.Of(t.Load), WarningsOf(t.Warnings),
                t.FirstMeasure is { } first
                    ? new FirstMeasureSummary(Math.Round(first.Measure.TestTime.TotalSeconds, 3), Math.Round(first.Measure.Wall.TotalSeconds, 3),
                        [.. ((CheckResult.Fail)first.Result).Findings.Select(f => f.Message)], LoadSummary.Of(first.Load), WarningsOf(first.Warnings))
                    : null,
                t.QueryCost, WarningsOf([.. t.Disclosed.Select(f => f.Message)]),
                t.LeftOut is { Models: false } tests ? tests.Count : null, t.LeftOut is { Models: true } models ? models.Count : null,
                t.Processor is { } used ? Math.Round(used.TotalSeconds, 3) : null, CoresUsed(t) is { } cores ? Math.Round(cores, 2) : null,
                t.Waiting.IsEmpty ? null : t.Waiting))], WarningsOf([.. warnings]), result.Models,
            request.Options.Reach is { } reach ? new ReachedSummary(reach.Modules, reach.Everything, reach.TestsLeftOut(tiers), reach.ModelsLeftOut(tiers), reach.NotRun) : null,
            record is null ? null : Scheduling.RunHistory.Json(record));
        File.WriteAllText(Path.Combine(caller, TestRun.SummaryFile), JsonSerializer.Serialize(summary, Written.Summary));
    }

    private sealed record Summary(string Run, string Result, double WallSeconds, double? FirstFailureSeconds, double? LastFailureSeconds, string? Budget,
        ImmutableArray<BuildSummary> Builds, double SetupSeconds, string? SetupBudget, ImmutableArray<SetupSummary> Setup,
        ImmutableArray<TierSummary> Tiers, ImmutableArray<string>? Warnings, JsonObject? Models, ReachedSummary? Reached, JsonNode? Record);

    /// <summary>What a <c>--reached</c> run was kept to, or why it ran everything, and what it left out.</summary>
    private sealed record ReachedSummary(ImmutableArray<string> Modules, string? Everything, int LeftOutTests, int LeftOutModels, ImmutableArray<TierNotRun> NotRun);

    private static ImmutableArray<string>? WarningsOf(ImmutableArray<string> warnings) => warnings.IsEmpty ? null : warnings;

    private sealed record BuildSummary(string Command, double WallSeconds, int Exit, string Result);

    private sealed record SetupSummary(string Step, string Detail, double WallSeconds, string Result);

    private sealed record TierSummary(string Name, string Result, string Selection, int Tests, int Failed, int Skipped, int Kept,
        double TestSeconds, double? Rate, long? Floor, double WallSeconds, double? FirstFailureSeconds, double? LastFailureSeconds,
        string? Budget, LoadSummary Load, ImmutableArray<string>? Warnings,
        FirstMeasureSummary? FirstMeasure, QueryCostReport? QueryCost, ImmutableArray<string>? NotJudged, int? LeftOutTests, int? LeftOutModels,
        double? ProcessorSeconds, double? CoresUsed, ImmutableArray<Drivers.WaitingGroup>? Waiting);

    /// <summary>The measure a re-measure replaced: its times, the timing findings it failed on, its load and its warnings.</summary>
    private sealed record FirstMeasureSummary(double TestSeconds, double WallSeconds, ImmutableArray<string> Findings, LoadSummary Load,
        ImmutableArray<string>? Warnings);

    /// <summary>The host's load over a measure: its stall share and factor, or <c>measured: false</c> on a host without PSI.</summary>
    private sealed record LoadSummary(bool Measured, double? Stall, double? Factor)
    {
        public static LoadSummary Of(HostLoad? load) =>
            load is { } l ? new(true, Math.Round(l.Stall, 3), Math.Round(l.Factor, 3)) : new(false, null, null);
    }

    // How many cores all that the tier started kept busy, over its own time. What runs in a container is not in it.
    private static double? CoresUsed(TierVerdict v) =>
        v.Processor is { } used && v.Measure.Wall - v.KeptWall is var wall && wall >= TimeSpan.FromSeconds(1) ? used / wall : null;

    private static string TierLine(TierVerdict v)
    {
        var (tier, m) = (v.Tier, v.Measure);
        var measured = tier.Reports != TestReport.None && v.Result is not (CheckResult.Missing or CheckResult.Unreadable);
        return Line([
            tier.Name,
            measured ? $"{m.Ran} tests" : null,
            v.LeftOut is { } left ? $"{left} left out" : null,
            measured && m.Failed > 0 ? $"{m.Failed} failed" : null,
            measured ? TierJudge.Seconds(m.TestTime) : null,
            measured && m.Rate is { } rate && double.IsFinite(rate) ? string.Create(CultureInfo.InvariantCulture, $"{rate:0}/s") : null,
            tier.Floor is { } floor ? $"floor {floor}" : null,
            $"wall {TierJudge.Seconds(m.Wall)}",
            tier.Budget is { } budget ? $"budget {budget}" : null,
            v.Selection == TierSelection.Whole ? tier.Runner is null ? "whole (declares no select)" : "whole (no filter for the selection)" : v.Selection == TierSelection.Selected && v.LeftOut is null ? "selected" : null,
            TimesJudged(tier) ? HostLoad.Describe(v.Load) : null,
            v.FirstMeasure is { } first ? $"re-measured (first wall {TierJudge.Seconds(first.Measure.Wall)}, {HostLoad.Describe(first.Load)})" : null,
            Word(v.Result),
        ]);
    }

    // Every route's numbers on a pass as on a fail: a score is read over time, not only when it breaks.
    private static IEnumerable<string> QueryCostLines(TierVerdict v)
    {
        if (v.QueryCost is not { } cost) yield break;
        var tier = v.Tier.Name;
        foreach (var route in cost.Routes)
            yield return Line([tier, "query-cost", route.Route, .. QueryCostNumbers(route.Measure), route.GrowthJudged || route.Measure.Reads == 0 ? null : "round trips not judged"]);
        yield return Line([tier, "query-cost", "total", .. QueryCostNumbers(cost.Total)]);
        foreach (var disclosed in v.Disclosed) yield return Line([tier, "query-cost", "not judged", disclosed.Message]);
    }

    private static string[] QueryCostNumbers(QueryCostMeasure m) =>
    [
        $"{m.Requests} requests", $"{m.Statements} statements", $"{m.Reads} reads", $"{m.RowsRead} rows read",
        $"{m.RowsWritten} rows written", $"{m.WriteStatements} write statements", $"{m.RepeatReads} repeat reads",
        $"cache {m.CacheScore?.ToString("0.00", CultureInfo.InvariantCulture) ?? "-"}",
        $"batch {m.BatchScore?.ToString("0.0", CultureInfo.InvariantCulture) ?? "-"}",
    ];

    private static bool TimesJudged(TestTier tier) => tier.Floor is not null || tier.Budget is not null || tier.RouteP95 is not null || tier.PerCall is not null;

    private static string Line(IEnumerable<string?> parts) => string.Join("  ", parts.Where(p => p is not null));

    private static string Command(PlanCommand command) => string.Join(' ', command.Argv);

    /// <summary>A result as the runner's lines and summary name it; a tier that passed is <c>ok</c>.</summary>
    private static string Word(CheckResult result) => result switch
    {
        CheckResult.Pass => "ok",
        CheckResult.Fail => "fail",
        CheckResult.Vacuous => "vacuous",
        CheckResult.ReportUnreadable => TestRun.ReportUnreadableResult,
        CheckResult.Unreadable => "unreadable",
        CheckResult.Missing => "missing",
        CheckResult.Stopped => "stopped",
        CheckResult.HostBusy => TestRun.HostBusyResult,
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, "not a check result"),
    };
}
