namespace Testwalk.Batching;

/// <summary>
/// What of a tier's queued work may start now: as many slots as the run may use (<see cref="ISlotCapacity"/>), at most
/// <paramref name="most"/>, less what the scheduler has taken back (<see cref="RoomFile"/>). It alone sets the queue's
/// <see cref="BatchQueue.Slots"/>; a tier's loop asks it what to start, and tells it when the room changed or a piece ended.
/// </summary>
public sealed class Admission
{
    private readonly ISlotCapacity _capacity;
    private readonly RoomFile _room;
    private readonly SlotCost _cost;
    private readonly BatchQueue _queue;
    private readonly int _most;

    public Admission(ISlotCapacity capacity, RoomFile room, SlotCost cost, BatchQueue queue, int most = SlotCount.Max)
    {
        (_capacity, _room, _cost, _queue, _most) = (capacity, room, cost, queue, most);
        room.Read();
        Allow(capacity.Plan.Slots);
    }

    /// <summary>The slots the run may use when the scheduler takes none back.</summary>
    public int Allowed { get; private set; }

    /// <summary>The slots that take work now, 0 for none.</summary>
    public int Slots => _queue.Slots;

    /// <summary>Whether the pieces past <see cref="Slots"/> stop now, not at their end.</summary>
    public bool AtOnce => _room.Now.AtOnce;

    /// <summary>Takes from the queue what may start now, each piece with the slot it runs in.</summary>
    public IEnumerable<(int Slot, WorkItem Item)> Start()
    {
        for (var slot = 0; slot < _queue.Slots; slot++)
            if (_queue.Take(slot) is { } item) yield return (slot, item);
    }

    /// <summary>Ends when the scheduler has given or taken room; <see cref="Refit"/> then goes by it.</summary>
    public Task RoomChangedAsync(CancellationToken ct) => _room.ChangedAsync(ct);

    public void Refit() => _queue.Slots = _room.Now.Fit(Allowed, _cost);

    /// <summary>Between waves: the run may get more room, and the work left may need less.</summary>
    public async Task AdjustAsync(CancellationToken ct) => Allow(await _capacity.AdjustAsync(_queue.QueuedCount, _queue.RunningCount, ct));

    private void Allow(int slots)
    {
        Allowed = Math.Clamp(slots, 1, _most);
        Refit();
    }
}
