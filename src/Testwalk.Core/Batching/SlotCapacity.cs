using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Testwalk.Batching;

/// <summary>
/// How many slots a tier's batches may use, for as long as they run. Without tman, a fixed count
/// (<see cref="SlotCount"/>). With tman, what tman says the run may use: under a tman run, what that run holds; started
/// on its own, one hold for the suite sized to the machine's free room, widened or narrowed between waves. testwalk never
/// runs the whole suite as one booking of a size it guessed, and never needs tman.
/// </summary>
public interface ISlotCapacity : IAsyncDisposable
{
    SlotPlan Plan { get; }

    /// <summary>The cores and memory the batches may use together, each booked with what its tests were measured to use; null where the slots are counted.</summary>
    Room? Room { get; }

    /// <summary>
    /// Between waves: the slot count for the work that is left (<paramref name="queued"/> pieces waiting,
    /// <paramref name="running"/> running). May widen when there is room and work, and narrows when the work left is less
    /// than the slots.
    /// </summary>
    Task<int> AdjustAsync(int queued, int running, CancellationToken ct);
}

/// <summary>A slot count that does not change: configured, or half the cores, or the one slot of a driver that runs batches in turn.</summary>
public sealed class FixedCapacity(SlotPlan plan, Room? room = null) : ISlotCapacity
{
    public SlotPlan Plan => plan;

    public Room? Room => room;

    public Task<int> AdjustAsync(int queued, int running, CancellationToken ct) => Task.FromResult(plan.Slots);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// The slots of a run nested in a tman run: what that run holds, read again between waves, because a capped run's grant
/// can grow after admission (it never shrinks). The slots widen when it has grown, and never narrow below what it held.
/// </summary>
public sealed class NestedCapacity(ITman tman, string runId, TimeProvider time, SlotPlan plan, Room room, SlotCost cost) : ISlotCapacity
{
    private DateTimeOffset _read = time.GetUtcNow();

    public SlotPlan Plan { get; private set; } = plan;

    public Room? Room { get; private set; } = room;

    public async Task<int> AdjustAsync(int queued, int running, CancellationToken ct)
    {
        if (queued > 0 && time.GetUtcNow() - _read >= TmanCapacity.AdjustEvery)
        {
            _read = time.GetUtcNow();
            if (TmanCapacity.Held(await tman.ListAsync(ct), runId) is { } h && TmanCapacity.FitSlots(h.Cores, h.MemMb, cost) > Plan.Slots)
                (Plan, Room) = (Plan with { Slots = TmanCapacity.FitSlots(h.Cores, h.MemMb, cost) }, new Room(h.Cores, h.MemMb, false));
        }
        return Plan.Slots;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>What testwalk asks of tman: its live runs, a machine queue's room, a hold, a release. Each answer is tman's JSON, or null when tman did not answer.</summary>
public interface ITman
{
    Task<JsonElement?> ListAsync(CancellationToken ct);

    Task<JsonElement?> QueueAsync(string queue, double cores, int memMb, CancellationToken ct);

    /// <summary>Takes a hold owned by <paramref name="pid"/>, waiting for admission up to <paramref name="wait"/>; its id, or null when it was not admitted.</summary>
    Task<string?> HoldAsync(string queue, double cores, int memMb, int pid, IReadOnlyDictionary<string, string> labels, TimeSpan wait, CancellationToken ct);

    Task ReleaseAsync(string id, CancellationToken ct);
}

/// <summary>
/// The slots tman allows. Under a tman run (<c>TMAN_RUN_ID</c> set), a run nested in it books nothing of its own, so the
/// slots must fit what that run holds: its admitted cores and memory (walking up to the run that was admitted, for a run
/// nested in another). Started on its own with tman on PATH, testwalk takes one hold for the suite (<c>tman hold --wait
/// --pid</c>, owned by this process, so it ends with it), sized to the default queue's free room, and runs its batches
/// under it; between waves it takes another hold of one slot when the queue admits one now and there is work for it, and
/// gives those back when the work left no longer needs them. The holds book this process's tree, which holds every
/// batch's driver, so the batches are booked once, by the hold, and nothing else books them.
/// </summary>
public sealed class TmanCapacity : ISlotCapacity
{
    /// <summary>How often between waves the capacity is looked at again.</summary>
    public static readonly TimeSpan AdjustEvery = TimeSpan.FromSeconds(30);

    private readonly ITman _tman;
    private readonly TimeProvider _time;
    private readonly string _queue;
    private readonly IReadOnlyDictionary<string, string> _labels;
    private readonly int _most;
    private readonly List<string> _extra = [];
    private string? _base;
    private int _baseSlots;
    private DateTimeOffset _adjusted;
    private SlotCost _cost = SlotCost.Driver;
    private bool _counted;

    private TmanCapacity(ITman tman, TimeProvider time, string queue, IReadOnlyDictionary<string, string> labels, int most, SlotPlan plan)
    {
        _tman = tman;
        _time = time;
        _queue = queue;
        _labels = labels;
        _most = most;
        Plan = plan;
        _adjusted = time.GetUtcNow();
    }

    public SlotPlan Plan { get; private set; }

    public Room? Room => _counted ? null : new(Plan.Slots * _cost.Cores, Plan.Slots * _cost.MemMb, false);

    /// <summary>
    /// The capacity for a tier: <paramref name="configured"/> slots when the run or the tier names them (booked in one
    /// hold when testwalk runs on its own beside tman); else under a tman run what it holds; else one hold sized to the
    /// free room; else, with no tman, half the cores. <paramref name="say"/> prints a line on the tier's output.
    /// </summary>
    public static async Task<ISlotCapacity> OpenAsync(int? configured, Func<string, string?> environment, ITman? tman, int cores,
        IReadOnlyDictionary<string, string> labels, Func<string, Task> say, TimeProvider? time, CancellationToken ct, SlotCost? cost = null)
    {
        time ??= TimeProvider.System;
        var c = cost ?? SlotCost.Driver;
        var standalone = SlotCount.Resolve(configured, cores, c);
        // Slots that somebody named are that many batches at once, whatever they use.
        var machine = configured is not null ? null : new Room(cores, Math.Max(standalone.Slots * c.MemMb, HalfTheMemoryMb), false);
        if (tman is null) return new FixedCapacity(standalone, machine);
        if (environment("TMAN_RUN_ID") is { Length: > 0 } runId)
        {
            if (configured is not null) return new FixedCapacity(standalone);
            var held = Held(await tman.ListAsync(ct), runId);
            if (held is not { } h) return new FixedCapacity(standalone with { Why = standalone.Why + "; the tman run it is in shows no booking" }, machine);
            var slots = FitSlots(h.Cores, h.MemMb, c);
            return new NestedCapacity(tman, runId, time, new SlotPlan(slots, $"the tman run it is in holds {h.Cores:0.#} cores, {h.MemMb} MB; "
                + $"{c.Cores} cores and {c.MemMb} MB a slot"), new Room(h.Cores, h.MemMb, false), c);
        }
        // On its own: one hold for the suite, sized to the room the machine has now.
        const string queue = "default";
        var most = configured ?? Math.Max(1, (int)(cores / c.Cores));
        var want = configured ?? Math.Clamp(FreeSlots(await tman.QueueAsync(queue, c.Cores, c.MemMb, ct), queue, c) ?? 1, 1, most);
        await say($"waiting for tman to admit a hold of {want * c.Cores} cores, {want * c.MemMb} MB for {want} slots");
        var id = await tman.HoldAsync(queue, want * c.Cores, want * c.MemMb, Environment.ProcessId, labels, TimeSpan.FromHours(8), ct);
        if (id is null) return new FixedCapacity(standalone with { Why = standalone.Why + "; tman admitted no hold" }, machine);
        return new TmanCapacity(tman, time, queue, labels, most, new SlotPlan(want, $"a tman hold of {want * c.Cores} cores, {want * c.MemMb} MB"))
        {
            _base = id,
            _baseSlots = want,
            _cost = c,
            _counted = configured is not null,
        };
    }

    public async Task<int> AdjustAsync(int queued, int running, CancellationToken ct)
    {
        var slots = _baseSlots + _extra.Count;
        // Narrow: what is left no longer needs the extra slots; the hold the run started with stays to the end.
        while (_extra.Count > 0 && queued + running < slots)
        {
            await _tman.ReleaseAsync(_extra[^1], ct);
            _extra.RemoveAt(_extra.Count - 1);
            slots--;
        }
        // Widen: more work waits than there are slots, and the queue admits one more slot now.
        if (queued > 0 && slots < _most && _time.GetUtcNow() - _adjusted >= AdjustEvery)
        {
            _adjusted = _time.GetUtcNow();
            var queue = await _tman.QueueAsync(_queue, _cost.Cores, _cost.MemMb, ct);
            if (AdmitsNow(queue, _queue)
                && await _tman.HoldAsync(_queue, _cost.Cores, _cost.MemMb, Environment.ProcessId, _labels, TimeSpan.FromSeconds(10), ct) is { } id)
            {
                _extra.Add(id);
                slots++;
            }
        }
        Plan = Plan with { Slots = slots };
        return slots;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _extra) await _tman.ReleaseAsync(id, CancellationToken.None);
        _extra.Clear();
        if (_base is not null) await _tman.ReleaseAsync(_base, CancellationToken.None);
        _base = null;
    }

    // Of the memory this process may use: a container's limit, else the machine's. The other half is everybody else's.
    private static int HalfTheMemoryMb => (int)Math.Min(int.MaxValue, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2 / (1024 * 1024));

    /// <summary>The slots <paramref name="cores"/> and <paramref name="memMb"/> fit, at least one.</summary>
    public static int FitSlots(double cores, int memMb, SlotCost? cost = null)
    {
        var c = cost ?? SlotCost.Driver;
        return Math.Clamp(Math.Min((int)Math.Floor(cores / c.Cores), memMb / c.MemMb), 1, SlotCount.Max);
    }

    /// <summary>
    /// What the tman run <paramref name="runId"/> holds, from <c>tman list --json</c>: its admitted cores and memory, or
    /// those of the run it is nested in, up the chain; null when no run on the way was admitted to a queue.
    /// </summary>
    public static (double Cores, int MemMb)? Held(JsonElement? list, string runId)
    {
        if (list is not { } l || !l.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return null;
        var byId = runs.EnumerateArray().Where(r => Str(r, "id") is not null).ToDictionary(r => Str(r, "id")!, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var id = runId; id is not null && seen.Add(id) && byId.TryGetValue(id, out var run); id = Str(run, "parentId"))
        {
            if (Num(run, "admittedCores") is { } cores && cores > 0)
                return (cores, (int)(Num(run, "admittedMemMb") ?? cores / SlotCost.Driver.Cores * SlotCost.Driver.MemMb));
        }
        return null;
    }

    /// <summary>The slots the queue's free room fits now (<c>tman queue --json</c>), or null when it does not say.</summary>
    public static int? FreeSlots(JsonElement? queues, string name, SlotCost? cost = null)
    {
        var c = cost ?? SlotCost.Driver;
        if (Queue(queues, name) is not { } q || !q.TryGetProperty("free", out var free)) return null;
        if (Num(free, "cores") is not { } cores || Num(free, "memMb") is not { } mem) return null;
        return Math.Max(0, Math.Min((int)Math.Floor(cores / c.Cores), (int)(mem / c.MemMb)));
    }

    /// <summary>Whether the queue would admit a run of one slot's cost now (its <c>probe.admitsNow</c>).</summary>
    public static bool AdmitsNow(JsonElement? queues, string name) =>
        Queue(queues, name) is { } q && q.TryGetProperty("probe", out var probe) && probe.TryGetProperty("admitsNow", out var now)
        && now.ValueKind == JsonValueKind.True;

    private static JsonElement? Queue(JsonElement? queues, string name)
    {
        if (queues is not { } j || !j.TryGetProperty("queues", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        foreach (var q in list.EnumerateArray())
            if (Str(q, "name") == name) return q;
        return null;
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}

/// <summary>tman on this host, asked through its command line with a bound on every call.</summary>
public sealed class TmanCli(string tman, string directory) : ITman
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>tman on <paramref name="path"/>, or null when it is not there (or <c>TESTWALK_TMAN=off</c>).</summary>
    public static TmanCli? Find(Func<string, string?> environment, string directory)
    {
        if (environment("TESTWALK_TMAN") is "off" or "0") return null;
        return Runs.ProgramPath.Resolve("tman", directory, environment("PATH")) is { } found ? new TmanCli(found, directory) : null;
    }

    public async Task<JsonElement?> ListAsync(CancellationToken ct) => Json(await RunAsync(["list", "--json"], Bound, ct));

    public async Task<JsonElement?> QueueAsync(string queue, double cores, int memMb, CancellationToken ct) =>
        Json(await RunAsync(["queue", queue, "--json", "--cores", cores.ToString(CultureInfo.InvariantCulture), "--mem", memMb.ToString(CultureInfo.InvariantCulture)], Bound, ct));

    public async Task<string?> HoldAsync(string queue, double cores, int memMb, int pid, IReadOnlyDictionary<string, string> labels, TimeSpan wait, CancellationToken ct)
    {
        ImmutableArray<string> argv =
        [
            "hold", "--wait", "--json", "--queue", queue, "--cores", cores.ToString(CultureInfo.InvariantCulture),
            "--mem", memMb.ToString(CultureInfo.InvariantCulture), "--pid", pid.ToString(CultureInfo.InvariantCulture),
            "--queue-timeout", $"{Math.Max(1, (int)wait.TotalSeconds)}s", .. labels.SelectMany(l => new[] { "--label", $"{l.Key}={l.Value}" }),
        ];
        var output = await RunAsync(argv, wait + Bound, ct);
        if (output is null) return null;
        foreach (var line in output.Split('\n'))
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("event", out var e) && e.GetString() == "admitted"
                    && doc.RootElement.TryGetProperty("id", out var id))
                    return id.GetString();
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    public async Task ReleaseAsync(string id, CancellationToken ct) => await RunAsync(["release", id, "--reason", "testwalk: the batches it booked are done"], Bound, ct);

    private static JsonElement? Json(string? output)
    {
        if (output is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // tman's stdout, or null when it could not run, failed, or took past its bound (then it is killed).
    private async Task<string?> RunAsync(ImmutableArray<string> args, TimeSpan bound, CancellationToken ct)
    {
        var start = new ProcessStartInfo(tman) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(bound);
        try
        {
            using var process = Runs.OrphanReaper.Start(start);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync(bounded.Token);
            var stderr = process.StandardError.ReadToEndAsync(bounded.Token);
            try
            {
                await process.WaitForExitAsync(bounded.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                if (ct.IsCancellationRequested) throw;
                return null;
            }
            var text = await stdout;
            await stderr;
            return process.ExitCode == 0 ? text : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }
}
