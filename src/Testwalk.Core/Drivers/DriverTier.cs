using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Testwalk.Batching;
using Testwalk.Engine;
using Testwalk.Git;
using Testwalk.Notify;
using Testwalk.Reports;
using Testwalk.Scheduling;

namespace Testwalk.Drivers;

/// <summary>A tier's driver as the file declares it: a built-in (<c>driver "go" ...</c>) or any program (<c>driver-command ...</c>).</summary>
public sealed record TierDriver(string? Builtin, ImmutableArray<string> Args, int Line)
{
    /// <summary>The built-in drivers testwalk ships, each run as <c>testwalk driver &lt;name&gt;</c>.</summary>
    public static readonly ImmutableArray<string> Builtins = ["dotnet", "go", "gtest", "ctest", "vitest", "playwright", "cargo"];

    public string Name => Builtin ?? Path.GetFileName(Args[0]);
}

/// <summary>
/// What a driver tier's run produced: the output a judge reads, the flakes it labelled, what it saw, how many tests it
/// did not run, and, when the infrastructure ended it (batches voided until the box drained, tests given up), why: never a
/// verdict on the change.
/// </summary>
public sealed record DriverTierRun(ProcessOutput Output, ImmutableArray<string> Flakes, ImmutableArray<TestObservation> Seen, int NotRun,
    string? Infrastructure = null)
{
    /// <summary>How many of its tests a run of the same inputs had proved before it was cut short; they were not run again.</summary>
    public int Kept { get; init; }

    /// <summary>How long that run's tier had taken: what its budget counts beside this run's own time.</summary>
    public TimeSpan KeptWall { get; init; }

    /// <summary>How long it waited to be admitted, had no room to run in, or was frozen: not the tier's own time.</summary>
    public TimeSpan Waited { get; init; }

    /// <summary>It had fewer slots than it could have used for a while, so its time says nothing about the change.</summary>
    public bool Squeezed { get; init; }

    /// <summary>How many of its tests the change does not reach, which a <c>--reached</c> run left out.</summary>
    public int LeftOut { get; init; }

    /// <summary>The host's CPU stall (<see cref="ICpuPressure"/>) while it waited, which was not the tier's either.</summary>
    public TimeSpan WaitedStall { get; init; }

    /// <summary>Its tool processes that kept less than <see cref="SlotCost.MostlyWaits"/> of a core busy for <see cref="WaitingGroup.Worth"/> or longer, the most time lost first.</summary>
    public ImmutableArray<WaitingGroup> Waiting { get; init; } = [];
}

/// <summary>
/// Tests that mostly waited: the group (or groups) one tool process ran, its seconds by the clock, its processor time, and its longest
/// tests. Nothing else makes a suite faster as cheaply as finding what they wait for.
/// </summary>
public sealed record WaitingGroup(string Group, double Seconds, double ProcessorSeconds, ImmutableArray<WaitingTest> Longest)
{
    /// <summary>The shortest time worth naming.</summary>
    public static readonly TimeSpan Worth = TimeSpan.FromSeconds(5);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Group}: {Seconds:0} s, {ProcessorSeconds / Seconds * 100:0} % processor; longest {string.Join(", ", Longest.Select(t => $"{t.Test} {t.Seconds:0.0} s"))}");
}

/// <summary>One test of a group that waited, and its seconds by the clock.</summary>
public sealed record WaitingTest(string Test, double Seconds);

/// <summary>
/// A driver tier's tests as <see cref="DriverTier.ListAsync"/> left them for <see cref="DriverTier.RunAsync"/>: those to run in order, and every
/// one chosen by its id, those among them a run that was cut short had proved, and how many a <c>--reached</c> run left out. It holds the driver that
/// listed them, and that driver's place, until the tier has run or the listing is disposed.
/// </summary>
public sealed class DriverListing : IAsyncDisposable
{
    private DriverClient? _driver;

    internal DriverListing(DriverClient driver, BatchPlace place, DriverHello hello, ImmutableArray<ScheduledTest> order,
        Dictionary<string, DriverTest> byId, Dictionary<string, KeptResult> kept, int leftOut, TimeSpan wall) =>
        (_driver, Place, Hello, Order, ById, Kept, LeftOut, Wall) = (driver, place, hello, order, byId, kept, leftOut, wall);

    public DriverHello Hello { get; }

    public ImmutableArray<ScheduledTest> Order { get; }

    public int LeftOut { get; }

    /// <summary>How many tests were chosen, those a run that was cut short had proved among them.</summary>
    public int Chosen => ById.Count;

    /// <summary>How long the listing took, the tier's builds not included.</summary>
    public TimeSpan Wall { get; }

    internal BatchPlace Place { get; }

    internal Dictionary<string, DriverTest> ById { get; }

    internal Dictionary<string, KeptResult> Kept { get; }

    /// <summary>The driver that listed, which the caller now ends.</summary>
    internal DriverClient TakeDriver()
    {
        var driver = _driver ?? throw new InvalidOperationException("the driver that listed has been taken or ended");
        _driver = null;
        return driver;
    }

    /// <summary>Asks the driver to go, and gives it 10 s.</summary>
    internal async Task EndDriverAsync(CancellationToken ct)
    {
        if (_driver is not { } driver) return;
        await driver.ByeAsync(ct);
        try { await driver.CloseAsync(TimeSpan.FromSeconds(10), ct); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        await driver.DisposeAsync();
        _driver = null;
    }

    /// <summary>Ends a driver nobody took and removes its place; the reason when that could not be done.</summary>
    internal async Task<string?> RemoveAsync()
    {
        if (_driver is { } driver) await driver.DisposeAsync();
        _driver = null;
        return Place.Remove();
    }

    public async ValueTask DisposeAsync() => await RemoveAsync();
}

/// <summary>
/// Runs one tier through its driver, failure-first: lists its tests, asks the driver's graph (and the module
/// map) what the change reaches, orders them (<see cref="Scheduler"/>), cuts the order into batches of about the
/// tier's target duration (<see cref="BatchPlan"/>), and runs them in order, so the likely failures run, and are
/// reported (<see cref="Notifier"/>), first. A driver that announces <c>parallel</c> runs each batch in a driver
/// process of its own, several at once (the slots: <see cref="SlotCount"/>), each batch with its own temporary
/// directory and name (<see cref="BatchPlace"/>); any other driver runs every batch in turn in the one process that
/// listed them. The lifecycle of each batch (queued, running, done or voided and requeued; the drain) is
/// <see cref="BatchQueue"/>'s. A test that fails is run once more alone (the tier's <c>flake-retries</c>, 1 unless it
/// says otherwise), in another slot's process when there is one: one that passes then is a flake, labelled and
/// remembered, and does not fail the tier. With fail-fast, the first failure that is not a flake stops new batches.
/// A scheduler that wants room back says so in the <see cref="RoomFile"/>: the run goes on in fewer slots, or waits in none.
/// Every result is written as one JUnit file in the tier's reports directory, named by test id, so the tier is judged,
/// counted and handed to the caller as any JUnit tier is.
/// </summary>
public sealed class DriverTier(TestTier tier, TierDriver driver, RunOptions options, Notifier notifier, TextWriter lines, string run,
    TimeProvider? time = null, ITman? tman = null, Func<string, string?>? environment = null, ICpuPressure? pressure = null)
{
    public const string ReportFile = "testwalk-driver.xml";

    /// <summary>How long a batch may go without a test's result before it is voided, unless the tier says (<c>batch-stall</c>).</summary>
    public static readonly TimeSpan DefaultStall = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TextWriter _lines = TextWriter.Synchronized(lines);
    private readonly object _gate = new();
    private readonly StringBuilder _stderr = new();

    /// <summary>Where each test that passes is noted, and what the tier goes on from; null keeps nothing.</summary>
    public KeptResults? Kept { get; init; }

    /// <summary>Told how many of the tier's tests have finished, and of how many: those kept from a run that was cut short are in both, and a test that runs again counts once.</summary>
    public Action<int, int>? Progress { get; init; }

    /// <summary>Asked at each failure: which service the tier needs has gone, if one has. The tier then ends, and that failure is no test's.</summary>
    public Func<CancellationToken, Task<string?>>? ServiceGone { get; init; }

    // What each tool process took, the last run of each test's; a retry's says nothing of the group.
    private readonly List<ToolCost> _costs = [];
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private long _started;
    private TimeSpan _listing;
    private TimeSpan _keptWall;
    private TimeSpan _waited;
    private LostTime? _lost;
    private volatile bool _squeezed;

    private TimeSpan Waited => _waited + (_lost?.Total ?? TimeSpan.Zero);
    private TimeSpan _waitedStall;
    private int _saidStopped;

    private string RunId => run;

    private string TierName => tier.Name;

    /// <summary>
    /// Starts the tier's driver and has it list: the tests <paramref name="selection"/> (and a <c>--reached</c> run) leaves, ordered, less those a run
    /// that was cut short had proved. What it returns holds the driver, which <see cref="RunAsync"/> takes over; one that is not run is disposed.
    /// </summary>
    public async Task<DriverListing> ListAsync(LedgeredProcesses processes, ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables,
        string repo, string reports, TestSelection selection, TestHistory history, CancellationToken ct)
    {
        _started = _time.GetTimestamp();
        var place = BatchPlace.Make(BatchesRoot(reports), run, tier.Name, "list", processes.Temps);
        DriverClient? lister = null;
        try
        {
            lister = Start(processes, argv, variables, place, "list");
            try
            {
                var hello = await lister.HelloAsync(repo, BuiltinArgs(place), ct);
                if (!hello.Can("list") || !hello.Can("run"))
                    throw new DriverFaultException($"driver {hello.Driver} does not announce list and run");
                var listed = await lister.ListAsync(ct);
                // The protocol's ids are unique in a tier: results, history and selection are keyed by them.
                if (listed.GroupBy(t => t.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
                    throw new CheckUnreadableException($"tier '{tier.Name}': driver {driver.Name} listed the test id '{twice.Key}' {twice.Count()} times; an id must be unique in its tier");
                foreach (var unmatched in tier.Marks.Unmatched([.. listed.Select(t => t.Unit).Distinct(StringComparer.Ordinal)]))
                    await _lines.WriteLineAsync($"{tier.Name}  '{unmatched}' (alone, side-by-side) matches no group of its tests, so it does nothing");
                var chosen = selection.Of(listed);
                var related = new HashSet<string>(await lister.GraphAsync(options.ChangedFiles, ct), StringComparer.Ordinal);
                var modules = options.Modules.ReachedBy(options.ChangedFiles);
                related.UnionWith(chosen.Where(t => t.File is { } file && modules.Any(m => m.Tests.Any(g => g.Matches(file)) || m.Owns(file))).Select(t => t.Id));
                ImmutableArray<ScheduledTest> order = options.Schedule
                    ? Scheduler.Order(tier.Name, chosen, history, new ScheduleContext(options.ChangedFiles.ToHashSet(StringComparer.Ordinal), related))
                    : [.. chosen.Select(t => new ScheduledTest(t, Bucket.Rest, 0, 0))];
                var leftOut = 0;
                if (options.Reach is { Everything: null })
                {
                    // A test whose file nobody knows runs: nothing says that the change does not reach it.
                    var reached = order.Where(o => o.Bucket <= Bucket.Related || (o.Test.File ?? history.Find(tier.Name, o.Test.Id)?.File) is null).ToImmutableArray();
                    (leftOut, order) = (order.Length - reached.Length, reached);
                }
                var byId = order.ToDictionary(o => o.Test.Id, o => o.Test, StringComparer.Ordinal);
                var kept = new Dictionary<string, KeptResult>(StringComparer.Ordinal);
                foreach (var k in Kept?.Kept ?? [])
                    if (k.Tier == tier.Name && byId.TryGetValue(k.Test, out var proved) && k.Inputs == proved.Inputs) kept[k.Test] = k;
                if (kept.Count > 0)
                {
                    _keptWall = TimeSpan.FromSeconds(kept.Values.Max(k => k.Wall));
                    _squeezed = kept.Values.Any(k => k.Squeezed);
                    order = [.. order.Where(o => !kept.ContainsKey(o.Test.Id))];
                    await _lines.WriteLineAsync($"{tier.Name}  {kept.Count} tests passed in a run that was cut short and are not run again; {order.Length} to go");
                }
                lock (_gate) Finished(kept.Keys, byId);
                await _lines.WriteLineAsync($"{tier.Name}  driver {hello.Driver} {hello.Version}: {listed.Length} tests listed, {order.Length} to run"
                    + (leftOut > 0 ? $", {leftOut} left out" : "")
                    + (options.Schedule ? "  " + string.Join(", ", order.GroupBy(o => o.Bucket).Select(g => $"{g.Key.ToString().ToLowerInvariant()} {g.Count()}")) : ""));
                var listing = new DriverListing(lister, place, hello, order, byId, kept, leftOut, _time.GetElapsedTime(_started));
                lister = null;
                return listing;
            }
            catch (DriverFaultException e)
            {
                throw new CheckUnreadableException($"its driver faulted: {e.Message}; its stderr ends: {DriverReplies.Clip(lister!.Stderr().Trim())}");
            }
        }
        catch
        {
            if (lister is not null) await lister.DisposeAsync();
            place.Remove();
            throw;
        }
    }

    // The tier's batches, beside its reports.
    private static string BatchesRoot(string reports) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reports)) ?? reports, "batches");

    /// <summary>Runs the tests of <paramref name="listing"/>, which <see cref="ListAsync"/> of this tier gave and this ends.</summary>
    public async Task<DriverTierRun> RunAsync(DriverListing listing, LedgeredProcesses processes, ImmutableArray<string> argv,
        IReadOnlyDictionary<string, string> variables, string repo, string reports, CancellationToken ct)
    {
        // What came between the listing and now (the run's services) is not the tier's time.
        (_started, _listing) = (_time.GetTimestamp(), listing.Wall);
        var (hello, order, byId, kept, leftOut) = (listing.Hello, listing.Order, listing.ById, listing.Kept, listing.LeftOut);
        var results = kept.Values.ToDictionary(k => k.Test,
            k => new Result(byId[k.Test], new DriverEvent(k.Test, DriverOutcome.Pass, k.Seconds, null, null, [])), StringComparer.Ordinal);
        var flakes = new List<string>();
        var seen = new List<TestObservation>();
        var log = new StringBuilder();
        var batchesRoot = BatchesRoot(reports);
        string? infrastructure = null;
        string? gone = null;
        var notRun = 0;
        try
        {
            var parallel = hello.Can("parallel");
            var configured = options.Slots ?? tier.Slots;
            // Tests that share a service (one served app, one database) ran one batch at a time before there were slots, and
            // may count on it: they do unless the tier says they are independent (`slots N`).
            var shares = configured is null && !tier.Needs.IsDefaultOrEmpty;
            var (opening, stalled) = (_time.GetTimestamp(), pressure?.SomeTotal());
            await using var capacity = parallel && !shares
                ? await TmanCapacity.OpenAsync(configured, environment ?? Environment.GetEnvironmentVariable, tman,
                    Environment.ProcessorCount, new Dictionary<string, string> { ["testwalk.run"] = run, ["testwalk.tier"] = tier.Name },
                    line => _lines.WriteLineAsync($"{tier.Name}  {line}"), _time, ct)
                : new FixedCapacity(new SlotPlan(1, !parallel ? "the driver runs one batch at a time"
                    : $"they share {string.Join(", ", tier.Needs.Select(n => n.ToString().ToLowerInvariant()))}; `slots N` runs them side by side"));
            _waited = _time.GetElapsedTime(opening);
            using var lost = _lost = new LostTime(_time, pressure);
            _waitedStall = HostLoad.Stalled(stalled, pressure?.SomeTotal());
            var slots = capacity.Plan;
            var target = options.BatchTarget ?? tier.BatchTarget ?? BatchPlan.TargetFor(order, slots.Slots);
            var batches = BatchPlan.Cut(order, target, slots.Slots, tier.Marks);
            IBatchRunner runner;
            if (parallel)
            {
                // Each batch gets a driver of its own; the lister has done its part.
                await listing.EndDriverAsync(ct);
                runner = new FreshDrivers(this, processes, argv, variables, repo, batchesRoot, reports);
            }
            else
            {
                var shared = new SharedDriver(this, listing.TakeDriver(), listing.Place, reports, processes, argv, variables, repo);
                runner = shared;
            }
            await _lines.WriteLineAsync($"{tier.Name}  {batches.Length} batch{(batches.Length == 1 ? "" : "es")} of about {target.TotalSeconds:0.#} s, "
                + $"{slots.Slots} slot{(slots.Slots == 1 ? "" : "s")} ({slots.Why})"
                + (capacity.Room is { } together && batches.Any(b => b.Cost != SlotCost.Driver)
                    ? string.Create(CultureInfo.InvariantCulture, $"; booked by measured use within {together.Cores:0.#} cores, {together.MemMb:0} MB") : ""));

            var room = RoomFile.Find(environment ?? Environment.GetEnvironmentVariable);
            using var following = room.Follow();
            if (following.Failed is { } unsaid) await _lines.WriteLineAsync($"{tier.Name}  cannot say that it would give room back: {unsaid}");
            var queue = new BatchQueue(batches);
            var admission = new Admission(capacity, room, SlotCost.Driver, queue, measured: true);
            var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
            var final = new HashSet<string>(StringComparer.Ordinal);
            var voided = new List<string>();
            var stall = tier.BatchStall ?? DefaultStall;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var running = new Dictionary<Task, (Task<BatchEnd> End, WorkItem Item, int Slot, CancellationTokenSource Yield)>();
            var asked = admission.RoomChangedAsync(stop.Token);
            if (admission.Slots < admission.Allowed) await SayRoomAsync();

            Task SayRoomAsync() => _lines.WriteLineAsync($"{tier.Name}  ROOM {admission.Slots} of {admission.Allowed} slots now"
                + (admission.Slots == 0 ? $": waiting for room with {queue.QueuedCount} pieces to go" : ""));

            // No room at all: no driver stays up, and the time until there is some is not the tier's.
            async Task WaitForRoomAsync(Task change)
            {
                if (runner is SharedDriver idle) await idle.EndAsync(atOnce: false, ct);
                var (idleFor, idleStall) = await lost.IdleAsync(change);
                _waited += idleFor;
                _waitedStall += idleStall;
            }
            try
            {
                while (true)
                {
                    if (admission.Slots < admission.Allowed) _squeezed = true;
                    foreach (var (slot, item) in admission.Start())
                    {
                        var yield = new CancellationTokenSource();
                        var task = RunItemAsync(runner, item, slot, byId, results, flakes, stall, yield.Token, stop.Token);
                        running[task] = (task, item, slot, yield);
                    }
                    if (queue.Finished) break;
                    // Work that no slot takes though there are slots would end as tests nobody ran and nobody missed.
                    if (running.Count == 0 && admission.Slots > 0) throw new InvalidOperationException($"{queue.QueuedCount} pieces are queued and no slot takes them");
                    if (running.Count == 0) await WaitForRoomAsync(asked);
                    var ended = await Task.WhenAny([.. running.Keys, asked]);
                    if (ended == asked)
                    {
                        await asked;
                        ct.ThrowIfCancellationRequested();
                        asked = admission.RoomChangedAsync(stop.Token);
                        admission.Refit();
                        await SayRoomAsync();
                        if (admission.AtOnce)
                        {
                            var past = queue.Past;
                            foreach (var r in running.Values.Where(r => past.Contains(r.Slot))) await r.Yield.CancelAsync();
                        }
                        continue;
                    }
                    var (ending, work, at, gave) = running[ended];
                    running.Remove(ended);
                    var end = await ending;
                    gave.Dispose();
                    if (end.Output is { Length: > 0 } said) log.AppendLine(said.TrimEnd());
                    if (end.Void is { } why)
                    {
                        var outcome = queue.Void(at, end.Reported, _time.GetUtcNow());
                        Unsay(work, end.Reported);
                        voided.Add($"{work.Name}: {why}");
                        await _lines.WriteLineAsync($"{tier.Name}  VOID {work.Name} (slot {at + 1}): {why}; "
                            + $"{outcome.Requeued?.Ids.Length ?? 0} tests requeued"
                            + (outcome.GivenUp.IsEmpty ? "" : $", {outcome.GivenUp.Length} given up after {VoidLimits.Default.MaxVoidsPerTest} voids")
                            + (outcome.Drained ? $"; {queue.VoidCount} voids in {VoidLimits.Default.DrainWindow.TotalMinutes:0} min: the box takes no more batches" : ""));
                        // What failed before the void did fail, and has its retry as in any batch.
                        foreach (var id in end.Failed) Next(id);
                        final.UnionWith(end.Final);
                        if (options.FailFast && final.Count > 0) queue.Stop();
                        continue;
                    }
                    if (end.Yielded is { } reason)
                    {
                        var again = queue.Yield(at, end.Reported);
                        Unsay(work, end.Reported);
                        await _lines.WriteLineAsync($"{tier.Name}  YIELD {work.Name} (slot {at + 1}): {reason}; "
                            + $"{work.Ids.Count(end.Reported.Contains)} of {work.Ids.Length} tests had reported, {again?.Ids.Length ?? 0} queued again");
                    }
                    else queue.Finish(at);
                    await admission.AdjustAsync(ct);
                    if (end.Yielded is null && !work.Ids.All(end.Reported.Contains) && ServiceGone is not null && await ServiceGone(ct) is { } without)
                        throw new ServiceGoneException(without);
                    // A test asked for and never reported did not pass: the protocol has the driver report it failed.
                    foreach (var id in end.Yielded is not null ? [] : work.Ids.Where(i => !end.Reported.Contains(i)))
                    {
                        if (work.Kind == WorkKind.Retry)
                        {
                            Next(id);
                            continue;
                        }
                        var missing = byId[id];
                        var e = new DriverEvent(id, DriverOutcome.Fail, null, $"driver {hello.Driver} never reported this test", null, []);
                        lock (_gate)
                        {
                            results[id] = new Result(missing, e);
                            Finished([id], byId);
                        }
                        await notifier.PublishAsync(Event("fail", missing, e), ct);
                        final.Add(id);
                    }
                    foreach (var id in end.Failed) Next(id);
                    final.UnionWith(end.Final);
                    if (end.Flaked is { } flaked)
                    {
                        Result retried;
                        lock (_gate) retried = results[flaked];
                        await notifier.PublishAsync(Event("flake", retried.Test, retried.Event), ct);
                    }
                    if (options.FailFast && final.Count > 0) queue.Stop();

                    // What goes back to the queue has no result yet, whatever its first report said.
                    void Unsay(WorkItem item, HashSet<string> reported)
                    {
                        if (item.Kind == WorkKind.Retry) return;
                        lock (_gate)
                            foreach (var id in item.Ids.Where(i => !reported.Contains(i))) results.Remove(id);
                    }

                    // A failed test runs again alone, in another slot's process when there is one, until its retries run out.
                    void Next(string id)
                    {
                        var tries = attempts.GetValueOrDefault(id);
                        if (tries < tier.FlakeRetries)
                        {
                            attempts[id] = tries + 1;
                            queue.Retry(id, work.Batch, tries + 1, at);
                        }
                        else
                            final.Add(id);
                    }
                }
            }
            catch (ServiceGoneException e)
            {
                gone = e.Message;
            }
            finally
            {
                following.Dispose();
                await stop.CancelAsync();
                if (running.Count > 0)
                {
                    try { await Task.WhenAll(running.Keys); }
                    catch (Exception) { }
                }
                if (runner is SharedDriver ended) await ended.EndAsync(atOnce: ct.IsCancellationRequested, ct);
            }
            notRun = queue.NotRunByStop;
            if (gone is not null)
            {
                notRun = byId.Keys.Count(id => !results.ContainsKey(id));
                infrastructure = $"{gone}; the tier ended there, {notRun} of its tests without a result";
                await _lines.WriteLineAsync($"{tier.Name}  {infrastructure}");
            }
            else if (queue.Drained || queue.GivenUp.Count > 0)
            {
                var left = queue.Drained ? queue.QueuedTests.Length : 0;
                notRun += left + queue.GivenUp.Count;
                infrastructure = $"the infrastructure ended the run, not a test: {voided.Count} batch{(voided.Count == 1 ? "" : "es")} voided "
                    + $"({string.Join("; ", voided.Take(3))}{(voided.Count > 3 ? $"; and {voided.Count - 3} more" : "")})"
                    + (queue.Drained ? $", and the box stopped taking batches; {left} tests never ran" : "")
                    + (queue.GivenUp.Count > 0 ? $"; {queue.GivenUp.Count} tests given up after {VoidLimits.Default.MaxVoidsPerTest} voids each ({string.Join(", ", queue.GivenUp.Take(5))})" : "");
                await _lines.WriteLineAsync($"{tier.Name}  {infrastructure}");
            }
        }
        finally
        {
            if (await listing.RemoveAsync() is { } why) _stderr.AppendLine(why);
        }
        var exit = 0;
        var costOf = new Dictionary<string, ToolCost>(StringComparer.Ordinal);
        foreach (var cost in _costs)
            foreach (var id in cost.Tests) costOf[id] = cost;
        foreach (var r in results.Values)
        {
            var outcome = flakes.Contains(r.Event.Test) ? 'K' : r.Event.Outcome switch { DriverOutcome.Pass => 'P', DriverOutcome.Fail => 'F', _ => 'S' };
            seen.Add(new TestObservation(tier.Name, r.Event.Test, r.Test.File, outcome, r.Event.Seconds) { Cost = costOf.GetValueOrDefault(r.Event.Test) });
            if (outcome == 'F') exit = 1;
        }
        // Tests that were left out for a failure that no result shows: whatever led there, it is no pass.
        if (notRun > 0 && exit == 0 && infrastructure is null)
            infrastructure = $"{notRun} tests were not run after a failure that no result shows";
        var waiting = Waiting(results);
        foreach (var w in waiting) await _lines.WriteLineAsync($"{tier.Name}  mostly waits  {w}");
        WriteJunit(Path.Combine(reports, ReportFile), tier.Name, results.Values, flakes, kept);
        var stdout = log.ToString();
        if (notRun > 0 && infrastructure is null)
        {
            stdout += $"{notRun} tests not run after the first failure (fail-fast)\n";
            await _lines.WriteLineAsync($"{tier.Name}  fail-fast: {notRun} tests not run after the first failure");
        }
        if (infrastructure is not null) stdout += infrastructure + "\n";
        string stderr;
        lock (_stderr) stderr = _stderr.ToString();
        return new DriverTierRun(new ProcessOutput(exit, stdout, stderr), [.. flakes], [.. seen], notRun, infrastructure)
        {
            Kept = kept.Count,
            KeptWall = _keptWall,
            Waited = Waited,
            Squeezed = _squeezed,
            LeftOut = leftOut,
            Waiting = waiting,
            WaitedStall = _waitedStall + (_lost?.Stall ?? TimeSpan.Zero),
        };
    }

    /// <summary>The most groups that are named as waiting: the ones worth looking at first.</summary>
    private const int MostWaiting = 10;

    private ImmutableArray<WaitingGroup> Waiting(Dictionary<string, Result> results) =>
    [
        .. _costs.Where(c => c.Seconds >= WaitingGroup.Worth.TotalSeconds && c.ProcessorSeconds < c.Seconds * SlotCost.MostlyWaits)
            .OrderByDescending(c => c.Seconds - c.ProcessorSeconds).Take(MostWaiting).Select(c =>
            {
                var tests = c.Tests.Where(results.ContainsKey).Select(id => results[id]).ToArray();
                var groups = tests.Select(t => t.Test.Unit).Distinct(StringComparer.Ordinal).ToArray();
                return new WaitingGroup(groups.Length <= 3 ? string.Join(", ", groups) : $"{string.Join(", ", groups.Take(3))} and {groups.Length - 3} more",
                    c.Seconds, c.ProcessorSeconds, [.. tests.Where(t => t.Event.Seconds is not null).OrderByDescending(t => t.Event.Seconds).Take(3)
                        .Select(t => new WaitingTest(t.Test.Display, t.Event.Seconds!.Value))]);
            }),
    ];

    // The built-in driver's arguments for a batch's hello (a driver-command's are its command line).
    private ImmutableArray<string> BuiltinArgs(BatchPlace place) => driver.Builtin is null ? [] : [.. driver.Args.Select(place.Fill)];

    private DriverClient Start(LedgeredProcesses processes, ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables, BatchPlace place, string what) =>
        new(processes.StartDriver($"tier '{tier.Name}' driver {what}", [.. argv.Select(place.Fill)], place.Variables(variables)), driver.Name);

    // The driver's stderr is kept as the tier's output, as it always was.
    private void Keep(DriverClient client)
    {
        var said = client.Stderr();
        if (said.Length == 0) return;
        lock (_stderr) _stderr.Append(said);
    }

    /// <summary>How one piece of work ended: the tests it reported, those that failed and may be retried, the failures no retry takes back, the one a retry labelled a flake, the driver's note, its void, and why it goes back to the queue though nothing failed.</summary>
    private sealed record BatchEnd(HashSet<string> Reported, List<string> Failed, List<string> Final, string? Flaked, string? Output, string? Void, string? Yielded = null);

    // Under _gate. A test that may be reported again has finished when its piece has; a driver may also report one nobody asked for.
    private void Finished(IEnumerable<string> tests, Dictionary<string, DriverTest> byId)
    {
        _finished.UnionWith(tests.Where(byId.ContainsKey));
        Progress?.Invoke(_finished.Count, byId.Count);
    }

    // Runs one piece of work in its slot: each event recorded and told as it comes. A driver may report one id more than once
    // (a test built for two frameworks): any failure wins, a retry is judged when its piece ends, and until then a pass of an
    // id that may come again proves nothing. `yield` stops it where it is: what is proved by then stands. So it does when the run was
    // paused; what is reported after that is dropped, since a test's own timers went on, and runs again.
    private async Task<BatchEnd> RunItemAsync(IBatchRunner runner, WorkItem item, int slot, Dictionary<string, DriverTest> byId,
        Dictionary<string, Result> results, List<string> flakes, TimeSpan stall, CancellationToken yield, CancellationToken ct)
    {
        await Task.Yield();
        using var either = CancellationTokenSource.CreateLinkedTokenSource(yield, ct);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var failed = new List<string>();
        var settled = new List<string>();
        string? flaked = null;
        var wanted = item.Ids.ToHashSet(StringComparer.Ordinal);
        var worst = new Dictionary<string, DriverEvent>(StringComparer.Ordinal);
        var open = new HashSet<string>(StringComparer.Ordinal);
        var lostBefore = _lost!.Total;
        async Task OnEvent(DriverEvent e)
        {
            if (_lost.Total > lostBefore)
            {
                // Unless it says otherwise of a test that had passed (its driver may not have said that it repeats): that runs again too.
                bool passed;
                lock (_gate)
                    passed = e.Outcome == DriverOutcome.Fail && worst.TryGetValue(e.Test, out var first) && first.Outcome != DriverOutcome.Fail && reported.Remove(e.Test);
                if (passed && Kept is not null) await Kept.NotPassedAsync(tier.Name, e.Test);
                return;
            }
            if (e.Outcome == DriverOutcome.Fail && ServiceGone is not null && await ServiceGone(either.Token) is { } gone)
            {
                // The probe's own time-out ran on in a pause as well.
                if (_lost.Total > lostBefore) return;
                // A pass it reported before is half its answer.
                lock (_gate) open.Add(e.Test);
                if (Kept is not null) await Kept.NotPassedAsync(tier.Name, e.Test);
                throw new ServiceGoneException(gone);
            }
            lock (_gate)
            {
                if (worst.TryGetValue(e.Test, out var before) && before.Outcome == DriverOutcome.Fail) return;
                worst[e.Test] = e;
            }
            var test = byId.GetValueOrDefault(e.Test) ?? new DriverTest(e.Test);
            var final = e.Final && e.Outcome == DriverOutcome.Fail;
            // A retry's results wait for its end, but for what no retry takes back: that stands, also of a test nobody asked for.
            if (item.Kind == WorkKind.Retry && !final) return;
            var again = test.Repeats && e.Outcome != DriverOutcome.Fail;
            lock (_gate)
            {
                reported.Add(e.Test);
                if (again) open.Add(e.Test);
                else open.Remove(e.Test);
                results[e.Test] = new Result(test, e);
                if (!again) Finished([e.Test], byId);
                if (final) settled.Add(e.Test);
                else if (e.Outcome == DriverOutcome.Fail && wanted.Contains(e.Test)) failed.Add(e.Test);
            }
            // A failure of none of the tests asked for (a race between them) is all of theirs to a next run, which has no other way to it.
            if (Kept is not null && e.Outcome == DriverOutcome.Fail && !wanted.Contains(e.Test))
                foreach (var id in item.Ids) await Kept.NotPassedAsync(tier.Name, id);
            if (Kept is not null && !again && wanted.Contains(e.Test))
            {
                if (e.Outcome == DriverOutcome.Pass) await NoteAsync(e);
                else await Kept.NotPassedAsync(tier.Name, e.Test);
            }
            // A failure that a retry may yet label a flake is told now: the point is to know at once.
            if (e.Outcome == DriverOutcome.Fail) await notifier.PublishAsync(Event("fail", test, e), ct);
        }
        // A pause is in its seconds; a retry's process ran one test of the group.
        void OnCost(ToolCost cost)
        {
            if (item.Kind == WorkKind.Retry || _lost.Total > lostBefore) return;
            lock (_gate) _costs.Add(cost);
        }
        string? output = null, why = null;
        string? yielded = null;
        try
        {
            (output, why) = await runner.RunAsync(item, slot, stall, OnEvent, OnCost, either.Token);
        }
        catch (OperationCanceledException) when (yield.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            yielded = "its room was asked for";
        }
        catch (Exception)
        {
            lock (_gate)
                foreach (var id in open.Where(i => results.TryGetValue(i, out var r) && r.Event.Outcome != DriverOutcome.Fail)) results.Remove(id);
            throw;
        }
        // Voided or yielded: what might have come again did not, and a retry was not judged. Both run again.
        if (yielded is null && _lost.Total > lostBefore) (yielded, why) = ("the run was paused", null);
        var came = why is null && yielded is null;
        DriverEvent[] whole;
        lock (_gate)
        {
            if (!came) reported.ExceptWith(open);
            whole = came ? [.. open.Select(i => worst[i])] : [];
            if (came) Finished(open, byId);
            if (item.Kind == WorkKind.Retry && came)
            {
                foreach (var e in worst.Values.Where(e => wanted.Contains(e.Test) && !settled.Contains(e.Test)))
                {
                    reported.Add(e.Test);
                    if (e.Outcome != DriverOutcome.Pass)
                    {
                        failed.Add(e.Test);
                        continue;
                    }
                    results[e.Test] = results[e.Test] with { Event = e with { Message = results[e.Test].Event.Message } };
                    flakes.Add(e.Test);
                    flaked = e.Test;
                }
            }
        }
        if (Kept is not null)
        {
            foreach (var e in whole.Where(e => wanted.Contains(e.Test) && e.Outcome == DriverOutcome.Pass)) await NoteAsync(e);
            // On disk before the slot takes the next piece: a run killed at any moment loses no piece that had ended.
            await Kept.SettleAsync(ct);
            await SayStoppedAsync();
        }
        lock (_gate) return new BatchEnd(reported, failed, settled, flaked, output, why, yielded);

        async Task NoteAsync(DriverEvent e)
        {
            await Kept!.PassedAsync(tier.Name, e.Test, e.Seconds, _keptWall + _listing + _time.GetElapsedTime(_started) - Waited, ct, _squeezed,
                byId.GetValueOrDefault(e.Test)?.Inputs);
            await SayStoppedAsync();
        }

        // Said when it happens: a run that is killed later has no other moment to say what --resume will not find.
        async Task SayStoppedAsync()
        {
            if (Kept!.Stopped is { } nothing && Interlocked.Exchange(ref _saidStopped, 1) == 0)
                await _lines.WriteLineAsync($"{tier.Name}  passed tests are no longer kept for a next run: {nothing}");
        }
    }

    /// <summary>Runs one piece of work in a slot; returns the driver's note and, when the work was voided, why.</summary>
    private interface IBatchRunner
    {
        Task<(string? Output, string? Void)> RunAsync(WorkItem item, int slot, TimeSpan stall, Func<DriverEvent, Task> onEvent, Action<ToolCost> onCost, CancellationToken ct);
    }

    // Runs a run request on a client, its deadline restarted by every event: silence past the bound, a driver that faults or
    // exits, and a tool killed from outside all void the work.
    private async Task<(string? Output, string? Void)> AskAsync(DriverClient client, WorkItem item, string reports, TimeSpan stall,
        Func<DriverEvent, Task> onEvent, Action<ToolCost> onCost, CancellationToken ct, Func<CancellationToken, Task>? before = null)
    {
        using var silence = new Silence(stall, _time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, silence.Token);
        try
        {
            if (before is not null) await before(bounded.Token);
            var done = await client.RunAsync(item.Ids, reports, async e =>
            {
                silence.Heard();
                await onEvent(e);
            }, bounded.Token, onCost);
            return (done.Output, done.Void is { } why ? $"its driver says {why}" : null);
        }
        catch (DriverFaultException e)
        {
            return (null, $"its driver faulted: {e.Message}; its stderr ends: {DriverReplies.Clip(client.Stderr().Trim())}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"no test reported for {stall.TotalSeconds:0} s (batch-stall)");
        }
        catch (IOException e)
        {
            return (null, $"its driver's pipe broke: {e.Message}");
        }
    }

    // A fresh driver per piece of work, in a place of its own: started, greeted, asked to run, closed, its place removed. What a piece
    // with a failure wrote into its reports goes to the tier's first, in a directory named for the piece, where no report is read from.
    private sealed class FreshDrivers(DriverTier owner, LedgeredProcesses processes, ImmutableArray<string> argv,
        IReadOnlyDictionary<string, string> variables, string repo, string root, string reports) : IBatchRunner
    {
        public async Task<(string? Output, string? Void)> RunAsync(WorkItem item, int slot, TimeSpan stall, Func<DriverEvent, Task> onEvent, Action<ToolCost> onCost, CancellationToken ct)
        {
            var place = BatchPlace.Make(root, owner.RunId, owner.TierName, item.Name, processes.Temps);
            var failed = false;
            var unreported = item.Ids.ToHashSet(StringComparer.Ordinal);
            try
            {
                DriverClient client;
                try
                {
                    client = owner.Start(processes, argv, variables, place, item.Name);
                }
                catch (CheckUnreadableException e)
                {
                    return (null, $"its driver could not start: {e.Message}");
                }
                await using (client)
                {
                    var result = await owner.AskAsync(client, item, place.Reports, stall, Heard, onCost, ct,
                        async token => await client.HelloAsync(repo, owner.BuiltinArgs(place), token));
                    if (result.Void is null)
                    {
                        await client.ByeAsync(ct);
                        try { await client.CloseAsync(TimeSpan.FromSeconds(10), ct); }
                        catch (Exception e) when (e is IOException or InvalidOperationException) { }
                    }
                    owner.Keep(client);
                    failed |= result.Void is not null || unreported.Count > 0;
                    return result;
                }
            }
            finally
            {
                if (failed) MoveReports(place.Reports, Path.Combine(reports, item.Name));
                if (place.Remove() is { } why)
                    lock (owner._stderr) owner._stderr.AppendLine(why);
            }

            Task Heard(DriverEvent e)
            {
                failed |= e.Outcome == DriverOutcome.Fail;
                unreported.Remove(e.Test);
                return onEvent(e);
            }
        }

        private void MoveReports(string from, string to)
        {
            try
            {
                if (Directory.Exists(from) && Directory.EnumerateFileSystemEntries(from).Any()) Directory.Move(from, to);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                lock (owner._stderr) owner._stderr.AppendLine($"could not keep the reports in {from}: {e.Message}");
            }
        }
    }

    // The one driver that listed the tests runs every piece of work in turn; one that died is started again (and lists
    // again, since it may keep what it listed) for the next.
    private sealed class SharedDriver(DriverTier owner, DriverClient lister, BatchPlace place, string reports, LedgeredProcesses processes,
        ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables, string repo) : IBatchRunner
    {
        private DriverClient? _client = lister;

        public async Task<(string? Output, string? Void)> RunAsync(WorkItem item, int slot, TimeSpan stall, Func<DriverEvent, Task> onEvent, Action<ToolCost> onCost, CancellationToken ct)
        {
            Func<CancellationToken, Task>? before = null;
            if (_client is null)
            {
                try
                {
                    _client = owner.Start(processes, argv, variables, place, item.Name);
                }
                catch (CheckUnreadableException e)
                {
                    return (null, $"its driver could not start again: {e.Message}");
                }
                var fresh = _client;
                before = async token =>
                {
                    await fresh.HelloAsync(repo, owner.BuiltinArgs(place), token);
                    await fresh.ListAsync(token);
                };
            }
            var whole = false;
            try
            {
                var result = await owner.AskAsync(_client, item, reports, stall, onEvent, onCost, ct, before);
                whole = result.Void is null;
                return result;
            }
            finally
            {
                // Voided, or stopped in the middle of a run request: its next answer would not be to the next question.
                if (!whole) await EndAsync(atOnce: true, ct);
            }
        }

        /// <summary>Ends the driver: asked to go and given 10 s, or, when the run is stopped (<paramref name="stop"/>, meanwhile too) or it answers no more, at once. It has ended also when this throws.</summary>
        public async Task EndAsync(bool atOnce, CancellationToken stop)
        {
            if (_client is not { } client) return;
            _client = null;
            await using (client)
            {
                if (!atOnce)
                {
                    await client.ByeAsync(stop);
                    try { await client.CloseAsync(TimeSpan.FromSeconds(10), stop); }
                    catch (Exception e) when (e is IOException or InvalidOperationException) { }
                }
                owner.Keep(client);
            }
        }
    }

    private TestEvent Event(string kind, DriverTest test, DriverEvent e)
    {
        var repro = !e.Repro.IsDefaultOrEmpty ? e.Repro : options.ReproFor(tier.Name, test.Id);
        return new TestEvent(kind, run, tier.Name, test.Id, test.Name, test.File, e.Seconds, e.Message ?? e.Output, Shell.Join(repro), repro)
        {
            Output = TestEvent.Clip(e.Output),
        };
    }

    // The results as JUnit, a testcase per test named by its id; a flake passes, its first failure kept in its output.
    private static void WriteJunit(string path, string tier, IEnumerable<Result> results, List<string> flakes,
        Dictionary<string, KeptResult> kept)
    {
        static string X(string? text) => Builtin.ToolProcess.Plain(text ?? "");
        var cases = results.OrderBy(r => r.Event.Test, StringComparer.Ordinal).Select(r =>
        {
            var element = new XElement("testcase", new XAttribute("name", X(r.Event.Test)));
            if (r.Test.File is { } file) element.Add(new XAttribute("file", file));
            if (r.Event.Seconds is { } s) element.Add(new XAttribute("time", s.ToString("0.###", CultureInfo.InvariantCulture)));
            if (r.Event.Outcome == DriverOutcome.Fail)
                element.Add(new XElement("failure", new XAttribute("message", X(r.Event.Message ?? "failed")), X(r.Event.Output ?? r.Event.Message)));
            else if (r.Event.Outcome == DriverOutcome.Skip)
                element.Add(new XElement("skipped", r.Event.Message is { } why ? new XAttribute("message", X(why)) : null));
            if (flakes.Contains(r.Event.Test)) element.Add(new XElement("system-out", X($"flaky: failed, then passed alone ({r.Event.Message})")));
            if (kept.TryGetValue(r.Event.Test, out var k))
                element.Add(new XElement("system-out", X($"kept: passed in run {k.Run}, which was cut short; not run again")));
            return element;
        }).ToArray();
        new XDocument(new XElement("testsuites", new XElement("testsuite", new XAttribute("name", tier), new XAttribute("tests", cases.Length), cases)))
            .Save(path);
    }

    private sealed record Result(DriverTest Test, DriverEvent Event);

    /// <summary>A service the tier needs has gone, so no result from here on is a test's.</summary>
    private sealed class ServiceGoneException(string message) : Exception(message);
}

/// <summary>Quoting an argv as a POSIX shell reads it back.</summary>
public static class Shell
{
    public static string Join(IEnumerable<string> argv) => string.Join(' ', argv.Select(Quote));

    public static string Quote(string arg) =>
        arg.Length > 0 && arg.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:,+@%".Contains(c)) ? arg : "'" + arg.Replace("'", "'\\''") + "'";
}
