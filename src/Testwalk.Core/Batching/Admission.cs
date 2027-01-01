namespace Testwalk.Batching;

/// <summary>
/// What of a tier's queued work may start now. Where the capacity names cores and memory (<see cref="ISlotCapacity.Room"/>) and the
/// tier's work is measured, each piece is booked with what its tests were measured to use, so that those that mostly wait
/// overlap; else a piece is a slot, as many as the run may use (<see cref="ISlotCapacity.Plan"/>), at most as many as the tier has work for.
/// From both goes what the scheduler has taken back (<see cref="RoomFile"/>). It alone sets the queue's <see cref="BatchQueue.Slots"/>
/// and <see cref="BatchQueue.Room"/>; a tier's loop asks it what to start, and tells it when the room changed or a piece ended.
/// </summary>
public sealed class Admission
{
    private readonly ISlotCapacity _capacity;
    private readonly RoomFile _room;
    private readonly SlotCost _cost;
    private readonly BatchQueue _queue;
    private readonly int _most;
    private readonly bool _measured;

    public Admission(ISlotCapacity capacity, RoomFile room, SlotCost cost, BatchQueue queue, int most = SlotCount.Max, bool measured = false)
    {
        (_capacity, _room, _cost, _queue, _most, _measured) = (capacity, room, cost, queue, most, measured && capacity.Room is not null);
        room.Read();
        Allow(capacity.Plan.Slots);
    }

    /// <summary>The slots the run may use when the scheduler takes none back.</summary>
    public int Allowed { get; private set; }

    /// <summary>The slots there is room for now, 0 for none.</summary>
    public int Slots { get; private set; }

    /// <summary>Whether the pieces past the room there is (<see cref="BatchQueue.Past"/>) stop now, not at their end.</summary>
    public bool AtOnce => _room.Now.AtOnce;

    /// <summary>Takes from the queue what may start now, each piece with the slot it runs in.</summary>
    public IEnumerable<(int Slot, WorkItem Item)> Start()
    {
        // Once more after each round that took something: a slot that left a retry to another may take a batch when the retry has started.
        for (var took = true; took;)
        {
            took = false;
            for (var slot = 0; slot < _queue.Slots; slot++)
                if (_queue.Take(slot) is { } item)
                {
                    took = true;
                    yield return (slot, item);
                }
        }
    }

    /// <summary>Ends when the scheduler has given or taken room; <see cref="Refit"/> then goes by it.</summary>
    public Task RoomChangedAsync(CancellationToken ct) => _room.ChangedAsync(ct);

    public void Refit()
    {
        Slots = _room.Now.Fit(Allowed, _cost);
        _queue.Slots = _measured && Slots > 0 ? SlotCount.Max : Slots;
        if (_measured) _queue.Room = _capacity.Room!.Within(_room.Now);
    }

    /// <summary>Between waves: the run may get more room, and the work left may need less.</summary>
    public async Task AdjustAsync(CancellationToken ct)
    {
        var (running, queued) = _queue.Booked;
        Allow(_measured
            ? await _capacity.AdjustAsync(SlotsOf(queued), SlotsOf(running), ct)
            : await _capacity.AdjustAsync(_queue.QueuedCount, _queue.RunningCount, ct));
    }

    // The slots that work of this size fills, the last one perhaps in part.
    private int SlotsOf(SlotCost booked) => (int)Math.Ceiling(Math.Max(booked.Cores / _cost.Cores, (double)booked.MemMb / _cost.MemMb) - 0.001);

    private void Allow(int slots)
    {
        Allowed = Math.Clamp(slots, 1, _most);
        Refit();
    }
}
