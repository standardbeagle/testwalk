using System.Collections.Immutable;

namespace Testwalk.Batching;

/// <summary>What one piece of queued work is: a batch of the plan, or a failed test's flake retry, run alone.</summary>
public enum WorkKind { Batch, Retry }

/// <summary>
/// One piece of work a slot takes: the tests it runs (in order), the batch they came from, whether it is a retry and
/// which attempt, and the slot it must not run in when another can take it (a retry avoids the slot whose process
/// failed the test, unless every other slot is busy; a requeued remainder avoids the slot that voided it).
/// </summary>
public sealed record WorkItem(int Id, int Batch, WorkKind Kind, ImmutableArray<string> Ids, int Attempt, int? AvoidSlot)
{
    /// <summary>The cores and memory it is booked with.</summary>
    public SlotCost Cost { get; init; } = SlotCost.Driver;

    /// <summary>Nothing runs beside it.</summary>
    public bool Alone { get; init; }

    /// <summary>The groups of which nothing else runs while it does.</summary>
    public ImmutableHashSet<string> Holds { get; init; } = [];

    /// <summary>The name a batch's processes are given (<c>{batch}</c>, <c>TESTWALK_BATCH</c>): unique in the tier's run.</summary>
    public string Name => Kind == WorkKind.Retry ? $"r{Id}" : $"b{Id}";
}

/// <summary>How a <see cref="BatchQueue"/> judges voids: when a test is given up, and when the box stops taking batches.</summary>
public sealed record VoidLimits(int MaxVoidsPerTest, int DrainVoids, TimeSpan DrainWindow)
{
    /// <summary>A test is given up after its third void; three voids within ten minutes drain the box.</summary>
    public static VoidLimits Default { get; } = new(3, 3, TimeSpan.FromMinutes(10));
}

/// <summary>What a void did: the work requeued for another slot (null when nothing was left), and the tests given up.</summary>
public sealed record VoidResult(WorkItem? Requeued, ImmutableArray<string> GivenUp, bool Drained);

/// <summary>
/// The batch lifecycle of one tier's run, as one single-threaded state machine (the runner calls it from one loop):
/// each piece of work is queued, taken by a slot (running), then finished (done) or voided. A void is the
/// infrastructure's, never a test's: the slot's driver died, was killed (the OOM killer's SIGKILL), made no progress
/// past its bound, or could not start. Its unreported tests are requeued at the front, to run in another slot when
/// there is one, and are never recorded as failed; a test voided <see cref="VoidLimits.MaxVoidsPerTest"/> times is
/// given up. <see cref="VoidLimits.DrainVoids"/> voids within <see cref="VoidLimits.DrainWindow"/> drain the box: it
/// takes no more work, what is running finishes, and the run ends with an infrastructure outcome, not a test failure.
/// A failed test's flake retry is the next work to start: while one is queued, no batch starts, whether the retry waits for room
/// or for a slot. It avoids the slot whose process failed it while another is idle. Fail-fast (<see cref="Stop"/>) drops
/// the queued batches but not the retries, which decide whether the failure is real.
/// Work starts only beside what it may run beside (<see cref="Fits"/>): within the cores and memory of <see cref="Room"/>, never two pieces of
/// one group, and nothing beside a piece that needs the machine alone. A batch that does not fit keeps its place, and
/// what is queued behind it may go first, but for more of the same group.
/// Work given back because the room was asked for (<see cref="Yield"/>) is no void: it counts towards nothing.
/// Model: models/batches.kdl.
/// </summary>
public sealed class BatchQueue
{
    private readonly LinkedList<WorkItem> _queued = new();
    private readonly Dictionary<int, WorkItem> _running = [];
    private readonly Dictionary<string, int> _voidsOf = new(StringComparer.Ordinal);
    private readonly List<DateTimeOffset> _voids = [];
    private readonly List<string> _givenUp = [];
    private readonly VoidLimits _limits;
    private readonly Dictionary<int, Batch> _batches;
    private int _nextId;

    public BatchQueue(IEnumerable<Batch> batches, VoidLimits? limits = null)
    {
        _limits = limits ?? VoidLimits.Default;
        _batches = batches.ToDictionary(b => b.Index);
        foreach (var batch in _batches.Values) _queued.AddLast(new WorkItem(_nextId++, batch.Index, WorkKind.Batch, batch.Ids, 0, null) { Cost = batch.Cost, Alone = batch.Alone, Holds = batch.Holds });
    }

    /// <summary>How many slots take work now, 0 for none; a slot past it finishes what it holds and takes nothing more.</summary>
    public int Slots { get; set; } = 1;

    /// <summary>What the running work may use together by its <see cref="WorkItem.Cost"/>; unlimited where only the slots count.</summary>
    public Room Room { get; set; } = Room.Unlimited;

    /// <summary>The cores and memory that the running and the queued work are booked with.</summary>
    public (SlotCost Running, SlotCost Queued) Booked => (Sum(_running.Values), Sum(_queued));

    /// <summary>The slots whose work is past what may run now, because <see cref="Slots"/> or <see cref="Room"/> became less: the first ones stay.</summary>
    public ImmutableArray<int> Past
    {
        get
        {
            var past = ImmutableArray.CreateBuilder<int>();
            var stays = new List<WorkItem>();
            foreach (var (slot, item) in _running.OrderBy(r => r.Key))
                if (slot >= Slots || stays.Count > 0 && !HasRoom(stays, item)) past.Add(slot);
                else stays.Add(item);
            return past.ToImmutable();
        }
    }

    /// <summary>The box voided too many batches too quickly: it takes no more work.</summary>
    public bool Drained { get; private set; }

    /// <summary>Fail-fast stopped the run: no more batches start (retries still do).</summary>
    public bool Stopped { get; private set; }

    /// <summary>The tests fail-fast left unrun: the batches queued when it stopped, and what a void returned after it.</summary>
    public int NotRunByStop { get; private set; }

    public int QueuedCount => _queued.Count;

    public int RunningCount => _running.Count;

    /// <summary>The tests the queue gave up on: voided too often, never run to an outcome. The infrastructure's.</summary>
    public IReadOnlyList<string> GivenUp => _givenUp;

    /// <summary>Every void, oldest first.</summary>
    public int VoidCount => _voids.Count;

    /// <summary>The tests still queued: the ones a drain or a stop left unrun.</summary>
    public ImmutableArray<string> QueuedTests => [.. _queued.SelectMany(w => w.Ids)];

    /// <summary>The slot <paramref name="id"/>'s queued work avoids, or null when it is not queued or avoids none.</summary>
    public int? AvoidedSlot(string id) => _queued.FirstOrDefault(w => w.Ids.Contains(id))?.AvoidSlot;

    /// <summary>Nothing runs, and nothing queued will be taken: the run is over.</summary>
    public bool Finished => _running.Count == 0 && (Drained || _queued.Count == 0);

    /// <summary>
    /// The next work for <paramref name="slot"/>, now running in it; null when it may take none: drained, the slot is
    /// past <see cref="Slots"/> or already busy, nothing queued fits beside what runs, what does avoids it while another slot could take it,
    /// or a retry waits.
    /// </summary>
    public WorkItem? Take(int slot)
    {
        if (NextFor(slot) is not { } node) return null;
        _queued.Remove(node);
        _running[slot] = node.Value;
        return node.Value;
    }

    /// <summary>What <see cref="Take"/> would hand <paramref name="slot"/> now, taking nothing.</summary>
    public WorkItem? Peek(int slot) => NextFor(slot)?.Value;

    private LinkedListNode<WorkItem>? NextFor(int slot)
    {
        if (Drained || slot < 0 || slot >= Slots || _running.ContainsKey(slot)) return null;
        var waiting = ImmutableHashSet<string>.Empty;
        // Small batches that start ahead of a retry keep the room it waits for, and then it runs last.
        var retryWaits = _queued.Any(w => w.Kind == WorkKind.Retry);
        for (var node = _queued.First; node is not null; node = node.Next)
        {
            if (retryWaits && node.Value.Kind == WorkKind.Batch) continue;
            // Only one slot, or the avoided one is the only slot: a fresh process in the same slot is the best there is.
            // A retry does not wait for a busy slot either.
            var avoids = node.Value.AvoidSlot == slot && (node.Value.Kind == WorkKind.Retry ? AnotherIsIdle(slot) : Slots > 1);
            if (!avoids && !waiting.Overlaps(node.Value.Holds) && Fits(node.Value)) return node;
            waiting = waiting.Union(node.Value.Holds);
        }
        return null;
    }

    private bool AnotherIsIdle(int slot) => Enumerable.Range(0, Slots).Any(s => s != slot && !_running.ContainsKey(s));

    // Whatever it is booked with, work runs when nothing else does.
    private bool Fits(WorkItem item) => _running.Count == 0
        || !item.Alone && !_running.Values.Any(r => r.Alone || r.Holds.Overlaps(item.Holds)) && HasRoom(_running.Values, item);

    // Whether the room holds the item beside the others. The thousandth: a sum of tenths is not exact.
    private bool HasRoom(IEnumerable<WorkItem> others, WorkItem item)
    {
        var all = Sum([.. others, item]);
        return !(all.Cores > Room.Cores + 0.001) && !(all.MemMb > Room.MemMb);
    }

    private static SlotCost Sum(IEnumerable<WorkItem> items) => items.Aggregate(new SlotCost(0, 0), (sum, i) => new(sum.Cores + i.Cost.Cores, sum.MemMb + i.Cost.MemMb));

    /// <summary>The work in <paramref name="slot"/> ended with every test it ran reported: done.</summary>
    public void Finish(int slot)
    {
        if (!_running.Remove(slot)) throw new InvalidOperationException($"slot {slot} is running nothing");
    }

    /// <summary>
    /// The work in <paramref name="slot"/> was voided at <paramref name="now"/>: the tests it did not report
    /// (<paramref name="reported"/> are kept) go back to the front of the queue to avoid this slot, less any voided
    /// too often, which are given up. Returns what was requeued and whether the box is now drained.
    /// </summary>
    public VoidResult Void(int slot, IReadOnlySet<string> reported, DateTimeOffset now)
    {
        if (!_running.Remove(slot, out var item)) throw new InvalidOperationException($"slot {slot} is running nothing");
        _voids.Add(now);
        var again = new List<string>();
        var gaveUp = new List<string>();
        foreach (var id in item.Ids.Where(i => !reported.Contains(i)))
        {
            var voids = _voidsOf[id] = _voidsOf.GetValueOrDefault(id) + 1;
            if (voids >= _limits.MaxVoidsPerTest) gaveUp.Add(id);
            else again.Add(id);
        }
        _givenUp.AddRange(gaveUp);
        WorkItem? requeued = null;
        if (again.Count > 0 && Stopped && item.Kind == WorkKind.Batch)
            NotRunByStop += again.Count;
        else if (again.Count > 0)
        {
            requeued = item with { Id = _nextId++, Ids = [.. again], AvoidSlot = slot };
            _queued.AddFirst(requeued);
        }
        if (_voids.Count(v => now - v <= _limits.DrainWindow) >= _limits.DrainVoids) Drained = true;
        return new VoidResult(requeued, [.. gaveUp], Drained);
    }

    /// <summary>
    /// The work in <paramref name="slot"/> was stopped because its room was asked for: the tests it did not report go back
    /// to their place in the order, ahead of every batch planned after them, as they were (the slot they avoid, the attempt
    /// they are). Nobody failed, so nothing counts towards giving a test up or draining the box. Returns what was requeued.
    /// </summary>
    public WorkItem? Yield(int slot, IReadOnlySet<string> reported)
    {
        if (!_running.Remove(slot, out var item)) throw new InvalidOperationException($"slot {slot} is running nothing");
        ImmutableArray<string> rest = [.. item.Ids.Where(i => !reported.Contains(i))];
        if (rest.IsEmpty) return null;
        if (Stopped && item.Kind == WorkKind.Batch)
        {
            NotRunByStop += rest.Length;
            return null;
        }
        var again = item with { Id = _nextId++, Ids = rest };
        // What a void returned, and a retry, came before the plan's order and goes back to the front.
        var node = _queued.First;
        while (node is not null && again.Kind == WorkKind.Batch && again.AvoidSlot is null
            && (node.Value.Kind == WorkKind.Retry || node.Value.AvoidSlot is not null || node.Value.Batch < again.Batch))
            node = node.Next;
        if (node is null) _queued.AddLast(again);
        else _queued.AddBefore(node, again);
        return again;
    }

    /// <summary>
    /// Queues <paramref name="id"/>'s flake retry (attempt <paramref name="attempt"/>) at the front, away from <paramref name="failedInSlot"/>.
    /// It is booked as its batch was, and runs beside the same.
    /// </summary>
    public WorkItem Retry(string id, int batch, int attempt, int failedInSlot)
    {
        var from = _batches[batch];
        var item = new WorkItem(_nextId++, batch, WorkKind.Retry, [id], attempt, failedInSlot)
        {
            Cost = from.Cost,
            Alone = from.Alone,
            Holds = from.Tests.FirstOrDefault(t => t.Test.Id == id)?.Test.Group is { } group ? from.Holds.Intersect([group]) : from.Holds,
        };
        // Behind the retries already queued, ahead of every batch: a retry decides whether a failure is real.
        var node = _queued.First;
        while (node is not null && node.Value.Kind == WorkKind.Retry) node = node.Next;
        if (node is null) _queued.AddLast(item);
        else _queued.AddBefore(node, item);
        return item;
    }

    /// <summary>Fail-fast: drops every queued batch (retries stay) and returns how many tests that left unrun.</summary>
    public int Stop()
    {
        if (Stopped) return 0;
        Stopped = true;
        var dropped = 0;
        for (var node = _queued.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Kind == WorkKind.Batch)
            {
                dropped += node.Value.Ids.Length;
                _queued.Remove(node);
            }
            node = next;
        }
        NotRunByStop += dropped;
        return dropped;
    }
}
