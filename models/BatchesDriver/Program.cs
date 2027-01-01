using System.Collections.Immutable;
using Statewalk.Driver;
using Testwalk.Batching;
using Testwalk.Drivers;
using Testwalk.Scheduling;

// The adapter between batches.kdl and testwalk's BatchQueue: each step is the call the driver tier's loop makes
// (Take, Finish, Retry, Void, Yield, Slots), and each state is read back from the queue. b1 and b2 are one-test batches (t1, t2); slots s1
// and s2 are the queue's slots 0 and 1. How the two stand to each other (Pair) is how the queue is made: with batches measured to use
// three of its four cores each, of one group, or with b1 marked to run alone.
return await DriverHost.RunAsync(new BatchesDriver());

sealed class BatchesDriver : IDriverHandler
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, string> TestOf = new() { ["b1"] = "t1", ["b2"] = "t2" };

    private BatchQueue _queue = Fresh("Fits");
    private string _pair = "Fits";
    // What each slot runs, as Take handed it out; checked against the queue's own count on every observation.
    private readonly Dictionary<int, WorkItem> _running = [];
    private readonly HashSet<string> _done = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stranded = new(StringComparer.Ordinal);
    // The retries, and those of them that were voided: the queue tells neither of a queued test.
    private readonly HashSet<string> _retries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _voidedRetries = new(StringComparer.Ordinal);
    private int? _firstFailedIn;

    private static BatchQueue Fresh(string pair) =>
        new([Batch(0, "t1", pair), Batch(1, "t2", pair)], new VoidLimits(MaxVoidsPerTest: 2, DrainVoids: 2, DrainWindow: TimeSpan.FromMinutes(10))) { Slots = 2, Room = new Room(4, 4096, false) };

    private static Batch Batch(int index, string id, string pair) =>
        new(index, Bucket.Rest, [new ScheduledTest(new DriverTest(id), Bucket.Rest, 1, 1) { Cores = pair == "TooMuch" ? 3 : 1, MemMb = 512 }], 1)
        {
            Alone = pair == "OneAlone" && index == 0,
            Holds = pair == "OneGroup" ? ["group"] : [],
        };

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "batches", Adapters = ["api"] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        Make("Fits");
        _running.Clear();
        _done.Clear();
        _stranded.Clear();
        _retries.Clear();
        _voidedRetries.Clear();
        _firstFailedIn = null;
        return Task.FromResult(DriverHost.Ok());
    }

    private Reply Make(string pair)
    {
        _queue = Fresh(_pair = pair);
        return DriverHost.Done();
    }

    public Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        if (r.Machine == "Room") return Task.FromResult(Resize(r.Action == "grow" ? 1 : -1));
        if (r.Machine == "Pair")
            return Task.FromResult(r.Action switch
            {
                // The queue is made once, before its run: not when a slot has taken or ended anything, or the room has changed.
                _ when _pair != "Fits" || _retries.Count > 0 || _queue is not { Slots: 2, VoidCount: 0, QueuedCount: 2 } => DriverHost.Refused("has-begun"),
                "measureTooMuch" => Make("TooMuch"),
                "cutOneGroup" => Make("OneGroup"),
                "markAlone" => Make("OneAlone"),
                _ => DriverHost.Unsupported(r.Action!),
            });
        var test = TestOf[r.Instance!];
        return Task.FromResult(r.Action switch
        {
            "take1" => Take(0, test, WorkKind.Batch),
            "take2" => Take(1, test, WorkKind.Batch),
            "retry1" => Take(0, test, WorkKind.Retry),
            "retry2" => Take(1, test, WorkKind.Retry),
            // The model fails a batch that was never voided, and no retry: a retry that fails has only ended.
            "fail" => SlotOf(test) is { } bad && _running[bad] is { Kind: WorkKind.Batch, AvoidSlot: null } ? Fail(bad, test) : DriverHost.Refused("not-running"),
            "finish" => SlotOf(test) is { } slot ? Finish(slot, test) : DriverHost.Refused("not-running"),
            "void" => SlotOf(test) is { } at ? Void(at, test) : DriverHost.Refused("not-running"),
            "yield" => SlotOf(test) is { } held && _running[held].Kind == WorkKind.Batch ? Yield(held) : DriverHost.Refused("not-running"),
            "strand" => Strand(test),
            _ => DriverHost.Unsupported(r.Action!),
        });
    }

    // A slot takes this batch only when it is what the queue would hand that slot: the slot is idle, the box takes work,
    // and nothing it may take is ahead of it. Otherwise the take is refused and the queue is left as it was.
    private Reply Take(int slot, string test, WorkKind kind)
    {
        if (_queue.Peek(slot) is not { } next || next.Kind != kind || !next.Ids.Contains(test)) return DriverHost.Refused("not-next");
        _running[slot] = _queue.Take(slot)!;
        return DriverHost.Done();
    }

    private Reply Finish(int slot, string test)
    {
        _queue.Finish(slot);
        _running.Remove(slot);
        _done.Add(test);
        return DriverHost.Done();
    }

    private Reply Fail(int slot, string test)
    {
        var batch = _running[slot].Batch;
        _queue.Finish(slot);
        _running.Remove(slot);
        _queue.Retry(test, batch, attempt: 1, failedInSlot: slot);
        _retries.Add(test);
        _firstFailedIn ??= slot;
        return DriverHost.Done();
    }

    private Reply Void(int slot, string test)
    {
        if (_retries.Contains(test)) _voidedRetries.Add(test);
        _queue.Void(slot, new HashSet<string>(StringComparer.Ordinal), Now);
        _running.Remove(slot);
        return DriverHost.Done();
    }

    private Reply Yield(int slot)
    {
        _queue.Yield(slot, new HashSet<string>(StringComparer.Ordinal));
        _running.Remove(slot);
        return DriverHost.Done();
    }

    private Reply Resize(int by)
    {
        if (_queue.Slots + by is < 0 or > 2) return DriverHost.Refused("no-such-room");
        _queue.Slots += by;
        return DriverHost.Done();
    }

    // The run is over with the box drained: every slot is asked once more and must take nothing.
    private Reply Strand(string test)
    {
        if (!_queue.Drained || !_queue.QueuedTests.Contains(test) || _stranded.Contains(test)) return DriverHost.Refused("not-stranded");
        for (var slot = 0; slot < _queue.Slots; slot++)
            if (!_running.ContainsKey(slot) && _queue.Take(slot) is { } taken)
            {
                _running[slot] = taken;
                return DriverHost.Done();
            }
        _stranded.Add(test);
        return DriverHost.Done();
    }

    private int? SlotOf(string test) => _running.FirstOrDefault(r => r.Value.Ids.Contains(test)) is { Value: not null } hit ? hit.Key : null;

    public Task<Reply> ObserveAsync(Request r, CancellationToken ct)
    {
        if (_queue.RunningCount != _running.Count)
            return Task.FromResult(Reply.Fault($"the queue runs {_queue.RunningCount} pieces of work; its slots were handed {_running.Count}"));
        var state = r.Machine switch
        {
            "Slot1" => _running.ContainsKey(0) ? "Busy" : "Idle",
            "Slot2" => _running.ContainsKey(1) ? "Busy" : "Idle",
            "Room" => _queue.Slots switch { 0 => "None", 1 => "One", _ => "Two" },
            "Pair" => _pair,
            "FirstFailure" => _firstFailedIn is { } failed ? $"InSlot{failed + 1}" : "None",
            "Box" => _queue.Drained ? "Drained" : _queue.VoidCount == 1 ? "OneVoid" : "Open",
            _ => BatchState(TestOf[r.Instance!]),
        };
        return Task.FromResult(DriverHost.Ok(state));
    }

    private string BatchState(string test)
    {
        if (_queue.GivenUp.Contains(test)) return "GivenUp";
        if (_done.Contains(test)) return "Done";
        var voided = _voidedRetries.Contains(test);
        if (_running.FirstOrDefault(r => r.Value.Ids.Contains(test)) is { Value: { } item } running)
            return (item.Kind == WorkKind.Retry ? voided ? "RetryAgain" : "Retrying" : item.AvoidSlot is null ? "In" : item.AvoidSlot == running.Key ? "Same" : "Again") + (running.Key + 1);
        if (_stranded.Contains(test)) return "Unrun";
        if (!_queue.QueuedTests.Contains(test)) return "Lost";
        // A requeued remainder carries the slot it avoids; the queue's own record says which.
        var back = voided ? "RetryBack" : _retries.Contains(test) ? "Retry" : "Back";
        return _queue.AvoidedSlot(test) is { } avoided ? $"{back}{avoided + 1}" : "Queued";
    }

    public Task ShutdownAsync() => Task.CompletedTask;
}
