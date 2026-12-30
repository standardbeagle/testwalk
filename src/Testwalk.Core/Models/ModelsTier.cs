using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Testwalk.Engine;
using Testwalk.Git;
using Testwalk.Notify;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Scheduling;

namespace Testwalk.Models;

/// <summary>
/// One node a models tier runs: a <c>statewalk</c> command (<c>check</c>, <c>tlc</c>, <c>run</c>), a <c>kw</c> command
/// (<c>check</c>, <c>verify</c>, <c>conform</c>, <c>diff</c>) on a kw app's source, or <c>tlc</c> on a hand-written
/// TLA+ module. <see cref="Args"/> starts with the model (the <c>.kdl</c>, the <c>.kw</c> or the <c>.tla</c>).
/// </summary>
public sealed record ModelCheck(string Command, ImmutableArray<string> Args, int Line)
{
    public const string Statewalk = "statewalk", Kw = "kw", Tlc = "tlc";

    public static readonly ImmutableArray<string> Commands = ["gen", "check", "tlc", "run"];
    public static readonly ImmutableArray<string> KwCommands = ["check", "verify", "conform", "diff"];

    /// <summary>The tool the node runs: <see cref="Statewalk"/>, <see cref="Kw"/> or <see cref="Tlc"/>.</summary>
    public string Tool { get; init; } = Statewalk;

    public string Model => Args[0];

    /// <summary>
    /// What names the node's own files beside the tier's reports (<c>statewalk-&lt;slot&gt;</c>, <c>tlc-&lt;slot&gt;</c>):
    /// its line, and for a node a model glob expanded, the line and the model's name, since every model it matched shares
    /// the line.
    /// </summary>
    public string Slot { get; init; } = Line.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The node's word for a model or a config that pins a known defect: the node passes while the checker finds the
    /// violation. On a <c>statewalk</c> node the invariant that must break may follow it.
    /// </summary>
    public const string ExpectViolation = "--expect-violation";

    /// <summary>Whether the node passes by a violation.</summary>
    public bool ExpectsViolation => Args.Contains(ExpectViolation);

    /// <summary>The invariant a <c>statewalk</c> node says must break; null when any may.</summary>
    public string? ExpectedInvariant => Tool == Statewalk && Args.IndexOf(ExpectViolation) is var at and >= 0 && NamesInvariant(Args, at) ? Args[at + 1] : null;

    /// <summary>The words statewalk is given: the node's, without <see cref="ExpectViolation"/> and its invariant.</summary>
    public ImmutableArray<string> StatewalkArgs =>
        Args.IndexOf(ExpectViolation) is var at and >= 0 ? Args.RemoveRange(at, NamesInvariant(Args, at) ? 2 : 1) : Args;

    /// <summary>The options of <c>statewalk check</c> and <c>statewalk tlc</c>.</summary>
    private static readonly ImmutableArray<string> StatewalkOptions = ["--out", "--image", "--memory", "--json"];

    // Not "starts with --": a quoted invariant name may.
    private static bool NamesInvariant(ImmutableArray<string> args, int at) =>
        at + 1 < args.Length && !StatewalkOptions.Contains(args[at + 1]);

    public const string PageOption = "--page";

    /// <summary>The first statewalk that runs a model at each level of the application, and walks one page alone.</summary>
    public static readonly Version LevelsSince = new(1, 10, 0);

    /// <summary>The page a <c>statewalk run</c> node walks alone; null when it runs the model's scenarios.</summary>
    public string? Page => IsRun && Args.IndexOf(PageOption) is var at and >= 0 && at + 1 < Args.Length ? Args[at + 1] : null;

    /// <summary>Whether a <c>statewalk run</c> node runs every level its model names: it has a binders file and names no binder.</summary>
    public bool EveryLevel => IsRun && Page is null && Args.Contains("--binders") && !Args.Contains("--binder");

    /// <summary>
    /// Whether the node may run its model at <paramref name="level"/>. A binder is at the level it is called like, and only its file
    /// says the level of one with another name. A run with <c>--driver</c>, or of one page, counts for no level.
    /// </summary>
    public bool MayDrive(string level) => EveryLevel
        || IsRun && Args.IndexOf("--binder") is var at and >= 0 && at + 1 < Args.Length && (Args[at + 1] == level || !LevelEvidence.Names.Contains(Args[at + 1]));

    private bool IsRun => Tool == Statewalk && Command == "run";

    /// <summary>The node's test id. statewalk's keep their first spelling (<c>check order.kdl</c>) so history carries over.</summary>
    public string Id => Tool switch
    {
        Statewalk => Page is { } page ? $"{Command} {Model} (page {page})" : $"{Command} {Model}",
        Tlc => Args.IndexOf("--config") is var c and >= 0 && c + 1 < Args.Length ? $"tlc {Model} ({Path.GetFileName(Args[c + 1])})" : $"tlc {Model}",
        _ => $"{Tool} {Command} {Model}",
    };

    /// <summary>
    /// Whether <c>testwalk fast</c> runs it: the static checks, which need no running product and no build.
    /// <c>statewalk run</c> drives a product; <c>kw conform</c> and <c>kw diff</c> are land-time checks.
    /// </summary>
    public bool Fast => (Tool, Command) is (Statewalk, "check" or "tlc") or (Kw, "check" or "verify") or (Tlc, _);
}

/// <summary>What a models tier's run produced: the output a judge reads, and the results to remember.</summary>
public sealed record ModelsTierRun(ProcessOutput Output, ImmutableArray<TestObservation> Seen)
{
    /// <summary>How long it waited to be admitted, had no room to run in, or was frozen: not the tier's own time.</summary>
    public TimeSpan Waited { get; init; }

    /// <summary>It had fewer slots than it could have used for a while, so its time says nothing about the change.</summary>
    public bool Squeezed { get; init; }

    /// <summary>The host's CPU stall while it waited, which was not the tier's either.</summary>
    public TimeSpan WaitedStall { get; init; }

    /// <summary>What each of the tier's models says about the application; empty when tman stopped the tier.</summary>
    public ImmutableArray<ModelVerdict> Models { get; init; } = [];
}

/// <summary>
/// A <c>models</c> tier: each <c>statewalk</c> node runs <c>statewalk &lt;command&gt; ... --json</c> through the run's
/// ledger, and its JSON becomes test results that join the run's verdict and its stream. <c>check</c> and
/// <c>tlc</c> are one test each (<c>check &lt;model&gt;</c>), failed by a violation, a deadlock, a truncated
/// exploration or a TLC finding, each named in its message, or with <c>--expect-violation</c> passed by a broken
/// invariant and failed by its absence; <c>run</c> is one test per scenario
/// (<c>run &lt;model&gt; &gt; &lt;scenario&gt;</c>, with the level before the scenario when the node runs every level), its <c>not_checked</c> a skip. statewalk's exit 2 (the model or the
/// scenarios do not load) fails the tier with its message; exit 3 (a driver or TLC fault) is unreadable, never the
/// change's. <c>tlc</c> runs under tman when this run is not already inside one, so its container carries a live
/// <c>tman.run</c> label.
/// <para>Each model's nodes are one batch, run in order in a slot of their own, with a batch directory and name
/// (<c>{batch.dir}</c>, <c>{batch}</c>, <c>TMPDIR</c>, <c>TESTWALK_BATCH</c>); the models run side by side, as many as the
/// slots (<see cref="Batching.TmanCapacity"/>), except that a tier that needs a service runs them in turn unless it names
/// <c>slots</c>.</para>
/// <para>A scheduler that wants room back says so in the <see cref="Batching.RoomFile"/>: a model in a slot past the room stops
/// before its next node, or where it is when asked at once, and goes on from there when there is room; the node that was
/// stopped runs again whole. The queue is a driver tier's (<see cref="Batching.BatchQueue"/>,
/// models/batches.kdl); what becomes of one model's commands is models/giveway.kdl.</para>
/// </summary>
public sealed class ModelsTier(TestTier tier, Notifier notifier, TextWriter lines, string run, int? slots = null,
    Batching.ITman? tman = null, Func<string, string?>? runEnvironment = null, ICpuPressure? pressure = null,
    Batching.RoomFile? roomFile = null)
{
    public const string ReportFile = "testwalk-models.xml";

    /// <summary>Told how many of the tier's nodes have ended, and of how many; one that is stopped for its room and runs again counts once.</summary>
    public Action<int, int>? Progress { get; init; }

    /// <summary>What each model owes the run. The tier's own nodes alone judge when nothing else is given.</summary>
    public ModelDuty? Duty { get; init; }

    private readonly Lock _told = new();
    private int _ended, _nodes;

    private sealed record Case(string Id, char Outcome, double? Seconds, string? Message, string? Output, ImmutableArray<string> Repro);

    /// <summary>One model's nodes (its gen, check, tlc and run, in the file's order): one batch, run in one slot.</summary>
    private sealed record Group(int Index, string Model, ImmutableArray<ModelCheck> Checks);

    /// <summary>What a group produced; its lines go to the tier's output whole, when it ends, so two models never interleave.</summary>
    private sealed class GroupRun
    {
        public readonly List<Case> Cases = [];
        public readonly StringBuilder Lines = new();
        public readonly StringBuilder Log = new();
        public readonly List<string> Faults = [];
        public readonly ModelEvidence Evidence = new();
        public bool Failed;
        public ProcessOutput? StoppedByTman;

        /// <summary>The node to run next: past the last when all have ended, else where a group that gave its room back goes on.</summary>
        public int Next;
        public Batching.BatchPlace? Place;
    }

    /// <summary>How a running group is asked for its room: before its next node, or where it is.</summary>
    private sealed class GiveWay : IDisposable
    {
        private readonly CancellationTokenSource _between = new(), _now = new();

        public CancellationToken Between => _between.Token;

        public CancellationToken Now => _now.Token;

        public async Task AskAsync(bool atOnce)
        {
            await _between.CancelAsync();
            if (atOnce) await _now.CancelAsync();
        }

        public void Dispose()
        {
            _between.Dispose();
            _now.Dispose();
        }
    }

    // Shared by the groups: one fetch of TLC's jar, one write of the coverage directory's .gitignore.
    private readonly SemaphoreSlim _jar = new(1, 1);
    private readonly Lock _coverage = new();

    public async Task<ModelsTierRun> RunAsync(LedgeredProcesses processes, IReadOnlyDictionary<string, string> variables, string reports,
        ImmutableArray<string> selection, Func<string, string?> environment, CancellationToken ct, string? repo = null)
    {
        repo ??= Environment.CurrentDirectory;
        var picked = Picked(tier.Models, selection);
        // A model's nodes stay together and in order (a run reads what its gen wrote); the models run side by side.
        var groups = tier.Models.Where(picked.Contains).GroupBy(m => m.Model, StringComparer.Ordinal)
            .Select((g, i) => new Group(i, g.Key, [.. g])).ToList();
        _nodes = groups.Sum(g => g.Checks.Length);
        Progress?.Invoke(0, _nodes);
        var configured = slots ?? tier.Slots;
        // Models that share a service (one served app, one database) would drive it at once, and a driver's reset in one
        // would land in another's scenario: they run in turn unless the tier says they are independent (`slots N`).
        var shared = configured is null && !tier.Needs.IsDefaultOrEmpty;
        var (opening, stalled) = (TimeProvider.System.GetTimestamp(), pressure?.SomeTotal());
        await using var capacity = groups.Count > 1 && !shared
            ? await Batching.TmanCapacity.OpenAsync(configured, runEnvironment ?? environment, tman, Environment.ProcessorCount,
                new Dictionary<string, string> { ["testwalk.run"] = run, ["testwalk.tier"] = tier.Name },
                line => lines.WriteLineAsync($"{tier.Name}  {line}"), null, ct, Batching.SlotCost.Model)
            : new Batching.FixedCapacity(new Batching.SlotPlan(1, shared
                ? $"they share {string.Join(", ", tier.Needs.Select(n => n.ToString().ToLowerInvariant()))}; `slots N` runs them side by side"
                : "one model"));
        var waited = TimeProvider.System.GetElapsedTime(opening);
        var waitedStall = HostLoad.Stalled(stalled, pressure?.SomeTotal());
        var allowed = Math.Min(capacity.Plan.Slots, Math.Max(1, groups.Count));
        if (groups.Count > 1) await lines.WriteLineAsync($"{tier.Name}  {groups.Count} models, {allowed} slots ({capacity.Plan.Why})");
        var root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reports)) ?? reports, "batches");
        using var lost = new Batching.LostTime(TimeProvider.System, pressure);
        var room = roomFile ?? Batching.RoomFile.Find(runEnvironment ?? environment);
        using var following = room.Follow();
        if (following.Failed is { } unsaid) await lines.WriteLineAsync($"{tier.Name}  cannot say that it would give room back: {unsaid}");
        room.Read();
        var results = groups.Select(_ => new GroupRun()).ToArray();
        var queue = new Batching.BatchQueue(groups.Select(Piece)) { Slots = room.Now.Fit(allowed, Batching.SlotCost.Model) };
        var running = new Dictionary<Task, (Task<string?> Ended, Group Group, int Slot, GiveWay Way)>();
        var squeezed = false;
        ProcessOutput? stopped = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var asked = room.ChangedAsync(stop.Token);
        if (queue.Slots < allowed) await SayRoomAsync();
        try
        {
            while (true)
            {
                if (queue.Slots < Math.Min(allowed, queue.QueuedCount + queue.RunningCount)) squeezed = true;
                for (var slot = 0; slot < queue.Slots; slot++)
                    if (queue.Take(slot) is { } item)
                    {
                        var (group, way) = (groups[item.Batch], new GiveWay());
                        var task = RunGroupAsync(group, results[group.Index], way, lost, processes, variables, reports, environment, root, repo, stop.Token);
                        running[task] = (task, group, slot, way);
                    }
                if (queue.Finished) break;
                if (running.Count == 0 && queue.Slots > 0) throw new InvalidOperationException($"{queue.QueuedCount} models are queued and no slot takes them");
                if (running.Count == 0)
                {
                    // No room at all: the time until there is some is not the tier's.
                    var (idle, idleStall) = await lost.IdleAsync(asked);
                    waited += idle;
                    waitedStall += idleStall;
                }
                var first = await Task.WhenAny([.. running.Keys, asked]);
                if (first == asked)
                {
                    await asked;
                    asked = room.ChangedAsync(stop.Token);
                    queue.Slots = room.Now.Fit(allowed, Batching.SlotCost.Model);
                    await SayRoomAsync();
                    // The last models, when they fit in the room, may stay in the slots they have: nothing else will be taken up.
                    if (queue.QueuedCount > 0 || running.Count > queue.Slots)
                        foreach (var r in running.Values.Where(r => r.Slot >= queue.Slots)) await r.Way.AskAsync(room.Now.AtOnce);
                    continue;
                }
                var (ending, finished, at, gave) = running[first];
                running.Remove(first);
                var goesBack = await ending;
                gave.Dispose();
                var result = results[finished.Index];
                if (goesBack is null)
                {
                    queue.Finish(at);
                    await lines.WriteAsync(result.Lines.ToString());
                    // tman stopped a node: no answer, and the exit goes to the judge, which reads it as tman's. What runs finishes.
                    if (stopped is null && result.StoppedByTman is { } byTman)
                    {
                        stopped = byTman;
                        queue.Stop();
                    }
                }
                else
                {
                    queue.Yield(at, ImmutableHashSet<string>.Empty);
                    await lines.WriteLineAsync($"{tier.Name}  YIELD {finished.Model} (slot {at + 1}): {goesBack}; "
                        + $"{result.Next} of {finished.Checks.Length} commands had ended, the rest is queued again");
                }
                if (groups.Count > 1)
                {
                    allowed = Math.Clamp(await capacity.AdjustAsync(queue.QueuedCount, queue.RunningCount, ct), 1, groups.Count);
                    queue.Slots = room.Now.Fit(allowed, Batching.SlotCost.Model);
                }
            }
        }
        finally
        {
            following.Dispose();
            // One group's fault ends the tier: none of the others outlives it, or starts its next node after the teardown.
            await stop.CancelAsync();
            if (running.Count > 0)
            {
                try { await Task.WhenAll(running.Keys); }
                catch (Exception) { }
            }
            // A model that gave its room back and was not taken up again still has its directory.
            foreach (var left in results) left.Place?.Remove();
        }
        waited += lost.Total;
        waitedStall += lost.Stall;
        var ran = results;
        ImmutableArray<ModelVerdict> verdicts = [];
        if (stopped is null) verdicts = await JudgeModelsAsync(groups, results, Duty ?? new ModelDuty([tier], KnownUndriven.None, repo), ct);
        var cases = ran.SelectMany(r => r.Cases).ToList();
        ImmutableArray<TestObservation> seen = [.. cases.Select(c => new TestObservation(tier.Name, c.Id, null, c.Outcome == 'N' ? 'S' : c.Outcome, c.Seconds))];
        if (stopped is not null) return new ModelsTierRun(stopped, seen) { Waited = waited, WaitedStall = waitedStall, Squeezed = squeezed };
        WriteJunit(Path.Combine(reports, ReportFile), cases);
        var faults = ran.SelectMany(r => r.Faults).ToList();
        var exit = ran.Any(r => r.Failed) ? 1 : 0;
        // A product failure is a verdict whatever else broke; with none, a fault leaves the tier unjudged, never passed.
        if (exit == 0 && faults.Count > 0)
            throw new CheckUnreadableException($"{faults.Count} model check{(faults.Count == 1 ? "" : "s")} did not run, for a driver or tool fault "
                + $"(never the product's): {string.Join("; ", faults.Take(5))}{(faults.Count > 5 ? $"; and {faults.Count - 5} more" : "")}");
        return new ModelsTierRun(new ProcessOutput(exit, "", string.Concat(ran.Select(r => r.Log.ToString()))), seen)
        {
            Waited = waited, WaitedStall = waitedStall, Squeezed = squeezed, Models = verdicts,
        };

        Task SayRoomAsync() => lines.WriteLineAsync($"{tier.Name}  ROOM {queue.Slots} of {allowed} slots now"
            + (queue.Slots == 0 ? $": waiting for room with {queue.QueuedCount} models to go" : ""));
    }

    /// <summary>
    /// Each model's standing once all its nodes have ended: one that fails its duty is a failed test of the tier, one the project knows to be
    /// undriven a skipped one, and the tier's lines give the three counts and what each driver has no binding for.
    /// </summary>
    private async Task<ImmutableArray<ModelVerdict>> JudgeModelsAsync(List<Group> groups, GroupRun[] results, ModelDuty duty, CancellationToken ct)
    {
        var verdicts = ImmutableArray.CreateBuilder<ModelVerdict>();
        foreach (var group in groups)
        {
            var result = results[group.Index];
            if (duty.Judge(group.Model, group.Checks[0].Tool, result.Evidence) is not { } verdict) continue;
            verdicts.Add(verdict);
            if (verdict.Failure is { } why)
            {
                ImmutableArray<string> repro = ["testwalk", "--tier", tier.Name, "--select", verdict.Id];
                result.Cases.Add(new Case(verdict.Id, 'F', null, why, null, repro));
                result.Failed = true;
                await notifier.PublishAsync(new TestEvent("fail", run, tier.Name, verdict.Id, verdict.Id, group.Model, null, why, Drivers.Shell.Join(repro), repro), ct);
            }
            else if (verdict.Standing == ModelStanding.Undriven)
            {
                if (verdict.Known) result.Cases.Add(new Case(verdict.Id, 'S', null, verdict.Why, null, []));
                await lines.WriteLineAsync($"UNDRIVEN {tier.Name} {verdict.Model}: {verdict.Why}");
            }
            if (!verdict.Levels.IsEmpty)
                await lines.WriteLineAsync($"LEVELS {tier.Name} {verdict.Model}: {string.Join(", ", verdict.Levels.Select(l => $"{l.Level} {l.Standing.ToString().ToLowerInvariant()} ({l.Judged} judged)"))}"
                    + (verdict.FirstFailedLevel is { } first ? $"; the product first differs at {first}" : ""));
            foreach (var level in verdict.Levels)
                foreach (var left in level.NotChecked) await lines.WriteLineAsync($"NOT CHECKED {tier.Name} {verdict.Model} > {level.Level}: {left}");
            if (!verdict.Unbound.IsEmpty)
                await lines.WriteLineAsync($"UNBOUND {tier.Name} {verdict.Model}: its driver has no binding for {string.Join(", ", verdict.Unbound)}");
        }
        if (verdicts.Count > 0) await lines.WriteLineAsync($"{tier.Name}  models: {ModelVerdict.Counts(verdicts.ToImmutable())}");
        return verdicts.ToImmutable();
    }

    private static Batching.Batch Piece(Group group) =>
        new(group.Index, Bucket.Rest, [new ScheduledTest(new Drivers.DriverTest(group.Model), Bucket.Rest, 0, 0)], 0);

    /// <summary>
    /// Whether the node runs a container. Ending the command that started one does not end the container, which would hold its memory
    /// while the scheduler took that for given back: such a node comes to its end.
    /// </summary>
    private static bool HoldsContainer(ModelCheck check) =>
        (check.Tool, check.Command) is (ModelCheck.Tlc, _) or (ModelCheck.Statewalk, "tlc") or (ModelCheck.Kw, "verify");

    private const string RoomAskedFor = "its room was asked for";

    /// <summary>
    /// One model's nodes in order, in a batch directory of their own (<c>{batch}</c>, <c>{batch.dir}</c> in their
    /// arguments, <c>TMPDIR</c> and <c>TESTWALK_BATCH</c> in their environment), removed when they end. Null then; why, when it gave
    /// its room back (<paramref name="way"/>) or was paused before its last node had ended: what had ended stands in <paramref name="result"/>, which
    /// the next call goes on from, in the same directory; a node stopped or paused in the middle runs again from its start.
    /// </summary>
    private async Task<string?> RunGroupAsync(Group group, GroupRun result, GiveWay way, Batching.LostTime lost, LedgeredProcesses processes, IReadOnlyDictionary<string, string> tierVariables,
        string reports, Func<string, string?> environment, string root, string repo, CancellationToken ct)
    {
        await Task.Yield();
        var place = result.Place ??= Batching.BatchPlace.Make(root, run, tier.Name, $"m{group.Index}");
        string? yielded = null;
        var variables = place.Variables(tierVariables);
        try
        {
            for (; result.Next < group.Checks.Length; result.Next++)
            {
                if (way.Between.IsCancellationRequested) return yielded = RoomAskedFor;
                var node = group.Checks[result.Next];
                var check = node with { Args = [.. node.Args.Select(place.Fill)] };
                var id = check.Id;
                List<Case> found;
                try
                {
                    RequireDocker(check, variables.TryGetValue("PATH", out var tierPath) ? tierPath : environment("PATH"));
                    if (check.Tool == ModelCheck.Tlc)
                    {
                        await _jar.WaitAsync(ct);
                        try
                        {
                            await TlcContainer.EnsureJarAsync(TlcContainer.JarPath(HostTools.Home(environment) ?? Path.GetTempPath()), ct);
                        }
                        catch (Exception e) when (e is HttpRequestException or IOException || e is TaskCanceledException && !ct.IsCancellationRequested)
                        {
                            throw new CheckUnreadableException($"tlc {check.Model}: tla2tools.jar is not cached and could not be fetched: {e.Message}");
                        }
                        finally
                        {
                            _jar.Release();
                        }
                        // The fetch may have taken a while, and a container that has started comes to its end.
                        if (way.Between.IsCancellationRequested) return yielded = RoomAskedFor;
                    }
                    var (argv, repro) = Command(check, reports, name => variables.TryGetValue(name, out var set) ? set : environment(name), repo);
                    var before = place.InTemp();
                    var lostBefore = lost.Total;
                    using var either = CancellationTokenSource.CreateLinkedTokenSource(HoldsContainer(check) ? CancellationToken.None : way.Now, ct);
                    ProcessOutput output;
                    try
                    {
                        output = await processes.RunAsync($"tier '{tier.Name}' {check.Tool} {check.Command}", argv, variables, either.Token);
                    }
                    catch (OperationCanceledException) when (way.Now.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        return yielded = GoBack(RoomAskedFor);
                    }
                    result.Log.AppendLine(output.Stderr.TrimEnd());
                    if (TmanExit.Judge(output.ExitCode, output.Printed) is not null)
                    {
                        result.StoppedByTman = output;
                        return null;
                    }
                    // The command's own timers went on in the pause, so what it says is no answer.
                    if (lost.Total > lostBefore) return yielded = GoBack("the run was paused");

                    string GoBack(string why)
                    {
                        foreach (var left in new[] { place.Forget(before), ForgetReports(reports, check) })
                            if (left is not null) result.Lines.AppendLine($"{tier.Name}  {left}");
                        return why;
                    }
                    if (check.Tool == ModelCheck.Statewalk && output.ExitCode == 2) await RequireLevelsAsync(check, output, processes, variables, ct);
                    found = check.Tool switch
                    {
                        ModelCheck.Kw => [KwCase(check, output, reports, repro)],
                        ModelCheck.Tlc => [TlcCase(check, output, reports, repro)],
                        _ => StatewalkCases(check, output, repro, tier.Name, result),
                    };
                }
                catch (CheckUnreadableException e)
                {
                    found = [new Case(id, 'N', null, e.Message, null, [])];
                    result.Evidence.Broken = true;
                }
                foreach (var c in found)
                {
                    result.Cases.Add(c);
                    if (c.Outcome == 'F')
                    {
                        result.Failed = true;
                        await notifier.PublishAsync(new TestEvent("fail", run, tier.Name, c.Id, c.Id, check.Model, c.Seconds, c.Message,
                            Drivers.Shell.Join(c.Repro), c.Repro), ct);
                    }
                    else if (c.Outcome == 'N')
                    {
                        result.Faults.Add($"{c.Id}: {c.Message}");
                        result.Lines.AppendLine($"NOT RUN {tier.Name} {c.Id}: {c.Message}");
                    }
                }
                var verb = check.Tool == ModelCheck.Tlc ? "tlc" : $"{check.Tool} {check.Command}";
                var notRun = found.Count(c => c.Outcome == 'N');
                result.Lines.AppendLine($"{tier.Name}  {verb} {check.Model}: {found.Count(c => c.Outcome == 'P')} passed, "
                    + $"{found.Count(c => c.Outcome == 'F')} failed, {found.Count(c => c.Outcome == 'S')} not checked"
                    + (notRun > 0 ? $", {notRun} not run" : "")
                    + (found.Count == 1 && found[0].Outcome == 'P' && found[0].Message is { } note ? $" ({note})" : ""));
                if (!check.Args.Contains("--coverage") && CoverageFile(check) is { } coverage && File.Exists(RunCoverage(reports, check)))
                {
                    // statewalk wrote it beside this run's reports (which a caller's reports receive); the repository's copy
                    // is replaced whole, by a rename, so a run that finishes beside this one never leaves half a file.
                    var published = Path.Combine(repo, coverage);
                    var staged = $"{published}.{run}.tmp";
                    File.Copy(RunCoverage(reports, check), staged, overwrite: true);
                    File.Move(staged, published, overwrite: true);
                    result.Lines.AppendLine($"{tier.Name}  coverage: {coverage}");
                }
                // Told in order, or a smaller count could be the last one said.
                lock (_told) Progress?.Invoke(++_ended, _nodes);
            }
            return null;
        }
        finally
        {
            if (yielded is null && place.Remove() is { } why) result.Lines.AppendLine($"{tier.Name}  {why}");
        }
    }

    /// <summary>TLC runs in a container: without docker its nodes say what is missing, and what to do without it, before anything is started.</summary>
    private static void RequireDocker(ModelCheck check, string? path)
    {
        if (!HoldsContainer(check) || check.Tool == ModelCheck.Kw || DockerCli.Find(path) is not null) return;
        throw new CheckToolMissingException($"{check.Id}: {HostTools.NotOnPath("docker")}. TLC runs in a container"
            + (check.Tool == ModelCheck.Statewalk
                ? $"; without docker, take this node out: `statewalk check` explores the same states, and TLC is the second opinion"
                : ""));
    }

    /// <summary>
    /// A statewalk from before levels refuses a node or a model that has them in words of its own (exit 2), so its version is asked for then,
    /// and the refusal says which one is needed.
    /// </summary>
    private async Task RequireLevelsAsync(ModelCheck check, ProcessOutput refused, LedgeredProcesses processes, IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        var modelHasThem = refused.Stderr.Contains("unknown node 'levels'", StringComparison.Ordinal) || refused.Stderr.Contains("unknown node 'page'", StringComparison.Ordinal);
        if (!check.EveryLevel && check.Page is null && !modelHasThem) return;
        if (await StatewalkVersionAsync($"tier '{tier.Name}' statewalk version", processes, variables, ct) is not { } said) return;
        var version = Number(said)!;
        if (version >= ModelCheck.LevelsSince) return;
        throw new CheckToolMissingException($"{check.Id}: this needs statewalk {ModelCheck.LevelsSince} or later, which runs a model at each level it names and walks one page alone; "
            + $"the one on PATH is {version} (`dotnet tool update --global Statewalk`)");
    }

    /// <summary>The version the statewalk on PATH says it is, a build's commit with it; null when it says none.</summary>
    public static async Task<string?> StatewalkVersionAsync(string label, LedgeredProcesses processes, IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        var said = await processes.RunAsync(label, [ModelCheck.Statewalk, "--version"], variables, ct);
        // "statewalk 1.8.0 (driver protocol 1)", or "1.8.0+<commit>".
        var word = said.Stdout.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
        return word is not null && Number(word) is not null ? word : null;
    }

    private static Version? Number(string version) => Version.TryParse(version.Split('+', '-')[0], out var number) ? number : null;

    /// <summary>Where statewalk writes a run node's coverage: this run's own reports, so no other writer shares the path.</summary>
    private static string RunCoverage(string reports, ModelCheck check) => Path.Combine(reports, $"statewalk-coverage-{check.Slot}.json");

    /// <summary>
    /// Removes what statewalk may have written beside the tier's reports before its command was stopped: half a coverage file must not
    /// be published as the next try's. The reason when it could not.
    /// </summary>
    public static string? ForgetReports(string reports, ModelCheck check)
    {
        try
        {
            File.Delete(RunCoverage(reports, check));
            var exports = Exports(reports, check);
            if (Directory.Exists(exports)) Directory.Delete(exports, recursive: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"could not clear what the stopped {check.Id} wrote: {e.Message}";
        }
    }

    /// <summary>Where statewalk's check and tlc write their exports, unless the node says where.</summary>
    private static string Exports(string reports, ModelCheck check) => Path.Combine(reports, $"statewalk-{check.Slot}");

    /// <summary>Where a models tier's coverage goes, relative to the repository; it ignores itself in git.</summary>
    public const string CoverageRoot = ".testwalk";

    /// <summary>A run node's coverage file: <c>.testwalk/coverage/&lt;tier&gt;/&lt;model&gt;.json</c>, with the node's line when two run nodes share a model.</summary>
    private string? CoverageFile(ModelCheck check)
    {
        // statewalk writes none for a page, which is part of a level.
        if (check.Command != "run" || check.Tool != ModelCheck.Statewalk || check.Page is not null) return null;
        var stem = Path.GetFileNameWithoutExtension(check.Model);
        var shared = tier.Models.Count(m => m.Tool == ModelCheck.Statewalk && m.Command == "run" && m.Page is null && Path.GetFileNameWithoutExtension(m.Model) == stem) > 1;
        return $"{CoverageRoot}/coverage/{tier.Name}/{stem}{(shared ? $"-{check.Slot}" : "")}.json";
    }

    /// <summary>
    /// The nodes a selection reaches: each whose id holds a selected item, or whose scenario a selected item names
    /// (<c>run m.kdl &gt; Scenario</c>), or whose model's standing does (<c>driven m.kdl</c>); and with a run node, the gen nodes that write the scenarios it reads, so a
    /// selected run never fails for scenarios nobody generated.
    /// </summary>
    public static HashSet<ModelCheck> Picked(ImmutableArray<ModelCheck> models, ImmutableArray<string> selection)
    {
        if (selection.IsDefaultOrEmpty) return [.. models];
        var picked = models.Where(m => selection.Any(s => m.Id.Contains(s, StringComparison.Ordinal)
            || s.StartsWith(m.Id + " > ", StringComparison.Ordinal) || s == ModelVerdict.IdOf(m.Model))).ToHashSet();
        foreach (var run in picked.Where(m => m.Tool == ModelCheck.Statewalk && m.Command == "run").ToList())
            foreach (var gen in models.Where(g => g.Tool == ModelCheck.Statewalk && g.Command == "gen"))
                if (gen.Args.IndexOf("--out") is var o and >= 0 && o + 1 < gen.Args.Length && run.Args.Skip(1).Contains(gen.Args[o + 1]))
                    picked.Add(gen);
        return picked;
    }

    /// <summary>The argv a node runs and the command that reproduces it by hand.</summary>
    private (ImmutableArray<string> Argv, ImmutableArray<string> Repro) Command(ModelCheck check, string reports, Func<string, string?> environment, string repo)
    {
        var inTman = !string.IsNullOrEmpty(environment("TMAN_RUN_ID"));
        var tman = !inTman && ProgramPath.Resolve("tman", repo, environment("PATH")) is not null;
        switch (check.Tool)
        {
            case ModelCheck.Kw:
            {
                var kw = environment("TESTWALK_KW") is { Length: > 0 } custom ? custom : "kw";
                var rest = KwDiff.WithoutTestwalkFlags(check.Args[1..]);
                ImmutableArray<string> repro = [kw, check.Command, "--source", check.Model, .. rest];
                ImmutableArray<string> argv = check.Command switch
                {
                    "verify" => [kw, "--error-format", "json", "verify", "--source", check.Model, .. rest, "--json"],
                    "diff" => [kw, "--error-format", "json", "diff", "--source", check.Model, .. rest, "--json"],
                    _ => [kw, "--error-format", "json", check.Command, "--source", check.Model, .. rest],
                };
                // kw verify runs TLC in a container, labelled with the tman run it is in.
                if (check.Command == "verify" && tman) argv = ["tman", "run", "--", .. argv];
                return (argv, repro);
            }
            case ModelCheck.Tlc:
            {
                var plan = TlcContainer.Plan(check, repo, TlcContainer.JarPath(HostTools.Home(environment) ?? Path.GetTempPath()));
                // The container's label must name a live tman run: the one this run is in, else one started for it.
                ImmutableArray<string> shell = ["sh", "-c", TlcContainer.LabelledShell, "tlc", .. plan.DockerArgv(null).Skip(2)];
                ImmutableArray<string> argv = tman ? ["tman", "run", "--", .. shell] : shell;
                return (argv, ["tman", "run", "--", .. plan.DockerArgv("$TMAN_RUN_ID")]);
            }
            default:
            {
                ImmutableArray<string> argv = ["statewalk", check.Command, .. check.StatewalkArgs, "--json"];
                // check and tlc write their exports; they go beside the tier's reports, never into the repository.
                if (check.Command is "check" or "tlc" && !check.Args.Contains("--out"))
                    argv = [.. argv, "--out", Exports(reports, check)];
                // run writes statewalk's coverage beside this run's own reports, never straight into the repository, where
                // another run in the same checkout may write the same model's; it is published to
                // .testwalk/coverage/<tier>/<model>.json once the node is done.
                if (check.Command == "run" && !check.Args.Contains("--coverage") && CoverageFile(check) is { } coverage)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo, coverage))!);
                    var ignore = Path.Combine(repo, CoverageRoot, ".gitignore");
                    lock (_coverage)
                        if (!File.Exists(ignore)) File.WriteAllText(ignore, "*\n");
                    argv = [.. argv, "--coverage", RunCoverage(reports, check)];
                }
                if (check.Command == "tlc" && tman) argv = ["tman", "run", "--", .. argv];
                // statewalk's own line passes once the model holds, so what failed is run again through testwalk.
                ImmutableArray<string> repro = check.ExpectsViolation
                    ? ["testwalk", "--tier", tier.Name, "--select", check.Id]
                    : ["statewalk", check.Command, .. check.StatewalkArgs];
                return (argv, repro);
            }
        }
    }

    private static List<Case> StatewalkCases(ModelCheck check, ProcessOutput output, ImmutableArray<string> repro, string tierName, GroupRun result)
    {
        var evidence = result.Evidence;
        var json = LastJson(output.Stdout);
        // exit 3 is a driver or tool fault; a run that got as far as its scenarios still says which ran.
        if (output.ExitCode == 3 && !(check.Command == "run" && json is { } ran && ran.TryGetProperty("scenarios", out _)))
            throw new CheckUnreadableException($"statewalk {check.Command} {check.Model} faulted (exit 3): {Excerpt(output)}");
        if (output.ExitCode == 2) evidence.Broken = true;
        else if (json is { } report) evidence.Read(check, report);
        if (check.Page is not null && json is { } walked && walked.TryGetProperty("page", out var rows))
            foreach (var left in LevelEvidence.NotCheckedOf(rows)) result.Lines.AppendLine($"NOT CHECKED {tierName} {check.Id}: {left}");
        return (check.Command, output.ExitCode, json) switch
        {
            // gen writes the scenarios a later run node reads: it passes by writing them.
            ("gen", 0, _) => [new Case(check.Id, 'P', null, null, null, repro)],
            (_, 2, _) => [new Case(check.Id, 'F', null, $"statewalk refused the input (exit 2): {ErrorOf(json) ?? Excerpt(output)}", output.Printed, repro)],
            (_, _, null) => throw new CheckUnreadableException($"statewalk {check.Command} {check.Model} printed no JSON (exit {output.ExitCode}): {Excerpt(output)}"),
            ("run", _, { } j) => Scenarios(check, j, tierName),
            (_, _, { } j) when check.ExpectsViolation => [Expected(check, j, output.ExitCode, repro)],
            (_, _, { } j) => [Whole(check.Id, check, j, output.ExitCode, repro)],
        };
    }

    private static Case KwCase(ModelCheck check, ProcessOutput output, string reports, ImmutableArray<string> repro)
    {
        var id = check.Id;
        // A diagnostic kw printed (--error-format json): its code says whether the app or the host is at fault.
        var diagnostic = LastJson(output.Stderr);
        var code = diagnostic is { } d ? Str(d, "code") ?? (d.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? Str(e, "code") : null) : null;
        if (code is not null && KwFaults.Contains(code))
            throw new CheckUnreadableException($"kw {check.Command} {check.Model} could not run ({code}): {Excerpt(output)}");
        switch (check.Command)
        {
            case "verify":
            {
                if (LastJson(output.Stdout) is not { } report)
                    return output.ExitCode == 0
                        ? new Case(id, 'P', null, null, null, repro)
                        : new Case(id, 'F', null, $"kw verify refused the app: {KwMessage(diagnostic, output)}", output.Printed, repro);
                File.WriteAllText(Path.Combine(reports, $"kw-verify-{check.Slot}.json"), report.GetRawText());
                return output.ExitCode == 0 && (!report.TryGetProperty("holds", out var h) || h.ValueKind != JsonValueKind.False)
                    ? new Case(id, 'P', null, KwVerify.Summary(report), null, repro)
                    : new Case(id, 'F', null, KwVerify.Failure(report), report.GetRawText(), repro);
            }
            case "diff":
            {
                if (output.ExitCode != 0 || LastJson(output.Stdout) is not { } report)
                    return new Case(id, 'F', null, $"kw diff refused the app: {KwMessage(diagnostic, output)}", output.Printed, repro);
                File.WriteAllText(Path.Combine(reports, $"kw-diff-{check.Slot}.json"), report.GetRawText());
                var summary = KwDiff.Summary(report);
                return KwDiff.Breach(report, check.Args) is { } breach
                    ? new Case(id, 'F', null, $"{breach}; {summary}", report.GetRawText(), repro)
                    : new Case(id, 'P', null, summary, null, repro);
            }
            default:
                return output.ExitCode == 0
                    ? new Case(id, 'P', null, null, null, repro)
                    : new Case(id, 'F', null, $"kw {check.Command}: {KwMessage(diagnostic, output)}", output.Printed, repro);
        }
    }

    /// <summary>kw's codes for a run that could not happen on this host: never the app's fault.</summary>
    private static readonly ImmutableHashSet<string> KwFaults =
        ["verify-docker-unavailable", "verify-tlc-image-missing", "verify-tlc-failed", "verify-io"];

    private static string KwMessage(JsonElement? diagnostic, ProcessOutput output) =>
        diagnostic is { } d && (Str(d, "message") ?? (d.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? Str(e, "message") : null)) is { } m
            ? (Str(d, "code") is { } c ? $"{c}: {m}" : m)
            : Excerpt(output);

    private static Case TlcCase(ModelCheck check, ProcessOutput output, string reports, ImmutableArray<string> repro)
    {
        var dir = Path.Combine(reports, $"tlc-{check.Slot}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tlc.out"), output.Printed);
        if (TlcContainer.Reported(output.Printed) is not var (exitCode, printed))
            throw new CheckUnreadableException($"tlc {check.Model}: the container's exit was never reported (exit {output.ExitCode}): {Excerpt(output)}");
        var verdict = TlcOutput.Read(printed, exitCode);
        return verdict switch
        {
            { Fault: { } fault } => throw new CheckUnreadableException($"tlc {check.Model} could not run: {fault}"),
            { Refused: { } why } => new Case(check.Id, 'F', null, $"TLC refused the spec: {why}", output.Printed, repro),
            // A config that pins a known defect (an as-built model) passes by finding it, and fails when it no longer does.
            { Findings.Length: > 0 } when check.ExpectsViolation =>
                new Case(check.Id, 'P', null, $"found as expected: {verdict.Findings[0].Split(", shortest trace")[0]}", null, repro),
            { Findings.Length: > 0 } => new Case(check.Id, 'F', null, string.Join("; ", verdict.Findings), printed, repro),
            _ when check.ExpectsViolation =>
                new Case(check.Id, 'F', null, $"{ModelCheck.ExpectViolation}: TLC found no violation ({verdict.Summary}); the defect this config pins is gone, or the config no longer reaches it", null, repro),
            _ => new Case(check.Id, 'P', null, verdict.Summary, null, repro),
        };
    }

    /// <summary>
    /// A model that must break an invariant. A deadlock or a truncated exploration is not what it pins: it passes only
    /// by an invariant, the named one if the node names one.
    /// </summary>
    private static Case Expected(ModelCheck check, JsonElement json, int exitCode, ImmutableArray<string> repro)
    {
        var broken = BrokenInvariants(check, json);
        var wanted = check.ExpectedInvariant;
        var found = wanted is null ? broken.FirstOrDefault() : broken.FirstOrDefault(rule => IsRule(check, rule, wanted));
        if (exitCode == 1 && found is not null) return new Case(check.Id, 'P', null, $"found as expected: invariant {found} is broken", null, repro);
        var missing = wanted is null ? "no invariant is broken" : $"invariant {wanted} is not broken";
        var instead = Holds(json, exitCode)
            ? "the model holds, so it no longer shows the defect it pins"
            : $"found instead: {Problems(check, json, exitCode)}";
        return new Case(check.Id, 'F', null, $"{ModelCheck.ExpectViolation}: {missing} in {check.Model}; {instead}", json.GetRawText(), repro);
    }

    /// <summary>The model's invariants a report says are broken, by the names the report gives them.</summary>
    private static List<string> BrokenInvariants(ModelCheck check, JsonElement json) =>
        json.TryGetProperty(check.Command == "tlc" ? "findings" : "violations", out var all) && all.ValueKind == JsonValueKind.Array
            ? [.. all.EnumerateArray().Where(v => Str(v, "kind") == "invariant").Select(v => Str(v, "rule")).OfType<string>()
                // TypeOK is the exported module's own, about its types: breaking it says nothing about the model's invariants.
                .Where(rule => check.Command != "tlc" || rule != "TypeOK")]
            : [];

    /// <summary>
    /// Whether a report's <paramref name="rule"/> is the model's invariant <paramref name="name"/>. TLC knows it by the
    /// name statewalk exports it under: <c>day-cap</c> is <c>Inv_day_cap</c>.
    /// </summary>
    private static bool IsRule(ModelCheck check, string rule, string name)
    {
        if (check.Command != "tlc") return rule == name;
        var exported = string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
        return rule == $"Inv_{(exported.Length > 0 && char.IsAsciiDigit(exported[0]) ? "M_" : "")}{exported}";
    }

    private static bool Holds(JsonElement json, int exitCode) => exitCode == 0 && json.TryGetProperty("ok", out var ok) && ok.GetBoolean();

    private static Case Whole(string id, ModelCheck check, JsonElement json, int exitCode, ImmutableArray<string> repro) =>
        Holds(json, exitCode)
            ? new Case(id, 'P', null, null, null, repro)
            : new Case(id, 'F', null, Problems(check, json, exitCode), json.GetRawText(), repro);

    private static string Problems(ModelCheck check, JsonElement json, int exitCode)
    {
        var problems = new List<string>();
        if (json.TryGetProperty("violations", out var violations) && violations.ValueKind == JsonValueKind.Array)
            foreach (var v in violations.EnumerateArray())
                problems.Add($"{Str(v, "kind")} {Str(v, "rule")}{(Str(v, "instance") is { } i ? $" ({i})" : "")}: {string.Join(" → ", v.TryGetProperty("path", out var p) ? p.EnumerateArray().Select(x => x.GetString()) : [])}");
        if (json.TryGetProperty("findings", out var findings) && findings.ValueKind == JsonValueKind.Array)
            foreach (var f in findings.EnumerateArray()) problems.Add($"{Str(f, "kind")} {Str(f, "rule")}");
        if (json.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True) problems.Add("the exploration was truncated");
        if (json.TryGetProperty("completed", out var c) && c.ValueKind == JsonValueKind.False) problems.Add("TLC did not complete");
        return problems.Count == 0 ? $"statewalk {check.Command} exited {exitCode}" : string.Join("; ", problems);
    }

    private static List<Case> Scenarios(ModelCheck check, JsonElement json, string tierName)
    {
        var cases = new List<Case>();
        if (!json.TryGetProperty("scenarios", out var scenarios) || scenarios.ValueKind != JsonValueKind.Array) return cases;
        foreach (var s in scenarios.EnumerateArray())
        {
            var name = Str(s, "name") ?? "?";
            var id = check.EveryLevel && Str(s, "level") is { } level ? $"{check.Id} > {level} > {name}" : $"{check.Id} > {name}";
            // The scenario alone, through testwalk, so its gen node runs first: statewalk's own line needs scenarios
            // already on disk.
            ImmutableArray<string> repro = ["testwalk", "--tier", tierName, "--select", id];
            var seconds = s.TryGetProperty("seconds", out var sec) && sec.ValueKind == JsonValueKind.Number ? sec.GetDouble() : (double?)null;
            switch (Str(s, "outcome"))
            {
                case "pass":
                    cases.Add(new Case(id, 'P', seconds, null, null, repro));
                    break;
                case "not_checked":
                    cases.Add(new Case(id, 'S', seconds, s.TryGetProperty("failure", out var reason) && reason.ValueKind == JsonValueKind.Object ? FailureOf(s) : null, null, repro));
                    break;
                case "error":
                    // A driver fault is never a verdict on the product: the scenario did not run, and the rest go on.
                    cases.Add(new Case(id, 'N', seconds, $"driver fault: {FailureOf(s)}", s.GetRawText(), repro));
                    break;
                default:
                    cases.Add(new Case(id, 'F', seconds, FailureOf(s), s.GetRawText(), repro));
                    break;
            }
        }
        // No scenario of an incomplete page failed. A level that is incomplete fails its model's `driven` test.
        if (json.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.Object && Str(page, "outcome") == "incomplete")
            cases.Add(new Case(check.Id, 'F', null, $"the page was not walked through: {Str(page, "message")}", page.GetRawText(), ["testwalk", "--tier", tierName, "--select", check.Id]));
        return cases;
    }

    /// <summary>
    /// A failed scenario's message, what differed first so it survives the one-line FAIL: statewalk's kind, each
    /// mismatch's expected and observed value (else statewalk's own message), the path, then where it was noticed. The path is
    /// the smallest statewalk found by replaying (<c>failure.shrunk</c>, which <c>shortestPath</c> has in words), else the
    /// shortest it confirmed, else the one the run took.
    /// <c>state-mismatch: m1 expected Invited, observed Active; path: invite on m1 as olive → remove on m1 as olive →
    /// restore on m1 as olive (pairs.feature:94: Do restore on m1 as olive)</c>.
    /// </summary>
    private static string FailureOf(JsonElement scenario)
    {
        if (!scenario.TryGetProperty("failure", out var f) || f.ValueKind != JsonValueKind.Object) return "failed";
        var text = new StringBuilder($"{Str(f, "kind")}: ");
        if (f.TryGetProperty("mismatches", out var mismatches) && mismatches.ValueKind == JsonValueKind.Array && mismatches.GetArrayLength() > 0)
            text.AppendJoin(", ", mismatches.EnumerateArray()
                .Select(m => $"{Str(m, "instance")} expected {Str(m, "expected")}, observed {Str(m, "observed")}"));
        else
            text.Append(Str(f, "message"));
        foreach (var name in (string[])["shortestPath", "path"])
        {
            if (!f.TryGetProperty(name, out var path) || path.ValueKind != JsonValueKind.Array || path.GetArrayLength() == 0) continue;
            text.Append("; path: ").AppendJoin(" → ", path.EnumerateArray().Select(step => step.GetString()));
            break;
        }
        if (Str(f, "at") is { } at) text.Append($" ({at})");
        // The table statewalk printed, one row per instance that differed, so a reader need not run it again.
        if (f.TryGetProperty("mismatches", out var rows) && rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() > 0)
        {
            text.Append("\n  instance | expected | observed");
            foreach (var m in rows.EnumerateArray()) text.Append($"\n  {Str(m, "instance")} | {Str(m, "expected")} | {Str(m, "observed")}");
        }
        return text.ToString();
    }

    private static JsonElement? LastJson(string stdout)
    {
        foreach (var line in stdout.Split('\n').Select(l => l.Trim()).Reverse())
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }
        // A pretty-printed object (kw's): parse from the last line that opens one, then the ones before it.
        var lines = stdout.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (!lines[i].TrimStart().StartsWith('{')) continue;
            try
            {
                using var whole = JsonDocument.Parse(string.Join('\n', lines[i..]));
                return whole.RootElement.Clone();
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static string? ErrorOf(JsonElement? json) =>
        json is { } j && Str(j, "message") is { } m
            ? m + (j.TryGetProperty("problems", out var p) && p.ValueKind == JsonValueKind.Array ? ": " + string.Join("; ", p.EnumerateArray().Select(x => x.GetString())) : "")
            : null;

    private static string Excerpt(ProcessOutput output) => output.Printed.Length <= 600 ? output.Printed : "…" + output.Printed[^600..];

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void WriteJunit(string path, List<Case> cases)
    {
        var elements = cases.Select(c =>
        {
            var e = new XElement("testcase", new XAttribute("name", c.Id));
            if (c.Seconds is { } s) e.Add(new XAttribute("time", s.ToString("0.###", CultureInfo.InvariantCulture)));
            if (c.Outcome == 'F') e.Add(new XElement("failure", new XAttribute("message", c.Message ?? "failed"), c.Output ?? ""));
            else if (c.Outcome == 'S') e.Add(new XElement("skipped", c.Message is { } why ? new XAttribute("message", $"not checked: {why}") : null));
            else if (c.Outcome == 'N') e.Add(new XElement("skipped", new XAttribute("message", $"not run: {c.Message}")));
            return e;
        }).ToArray();
        new XDocument(new XElement("testsuites", new XElement("testsuite", new XAttribute("name", "models"), new XAttribute("tests", elements.Length), elements))).Save(path);
    }
}
