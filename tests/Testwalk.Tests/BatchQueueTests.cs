using System.Collections.Immutable;
using Testwalk.Batching;
using Testwalk.Drivers;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

/// <summary>The batch lifecycle: queued, running, done or voided and requeued; retries away from their slot; the drain.</summary>
[Trait("Tier", "Unit")]
public sealed class BatchQueueTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static Batch B(int index, params string[] ids) =>
        new(index, Bucket.Rest, [.. ids.Select(i => new ScheduledTest(new DriverTest(i), Bucket.Rest, 0.1, 1))], ids.Length);

    private static HashSet<string> Reported(params string[] ids) => new(ids, StringComparer.Ordinal);

    [Fact]
    public void Slots_take_the_batches_in_order_one_each_and_a_slot_past_the_count_takes_none()
    {
        var queue = new BatchQueue([B(0, "a"), B(1, "b"), B(2, "c")]) { Slots = 2 };

        Assert.Equal(["a"], queue.Take(0)!.Ids.ToArray());
        Assert.Null(queue.Take(0));
        Assert.Equal(["b"], queue.Take(1)!.Ids.ToArray());
        Assert.Null(queue.Take(2));
        queue.Finish(0);
        Assert.Equal(["c"], queue.Take(0)!.Ids.ToArray());
        queue.Finish(0);
        queue.Finish(1);
        Assert.True(queue.Finished);
    }

    [Fact]
    public void A_void_requeues_the_unreported_tests_at_the_front_for_another_slot()
    {
        var queue = new BatchQueue([B(0, "a", "b", "c"), B(1, "d")]) { Slots = 2 };
        queue.Take(0);

        var result = queue.Void(0, Reported("a"), Now);

        Assert.Equal(["b", "c"], result.Requeued!.Ids.ToArray());
        Assert.Equal(0, result.Requeued.AvoidSlot);
        Assert.False(result.Drained);
        // Slot 0 voided it, so it skips the remainder and takes the next batch; slot 1 takes the remainder.
        Assert.Equal(["d"], queue.Take(0)!.Ids.ToArray());
        Assert.Equal(["b", "c"], queue.Take(1)!.Ids.ToArray());
    }

    [Fact]
    public void Work_given_back_returns_to_its_place_and_counts_towards_nothing()
    {
        var queue = new BatchQueue([B(0, "a", "b"), B(1, "c", "d"), B(2, "e")]) { Slots = 2 };
        for (var i = 0; i < 5; i++)
        {
            queue.Take(0);
            queue.Take(1);
            Assert.Equal(["c", "d"], queue.Yield(1, Reported())!.Ids.ToArray());
            Assert.Equal(["a", "b"], queue.Yield(0, Reported())!.Ids.ToArray());
        }

        Assert.False(queue.Drained);
        Assert.Equal(0, queue.VoidCount);
        Assert.Equal(["a", "b", "c", "d", "e"], queue.QueuedTests.ToArray());
        queue.Take(0);
        Assert.Equal(["b"], queue.Yield(0, Reported("a"))!.Ids.ToArray());
        queue.Take(0);
        Assert.Null(queue.Yield(0, Reported("b")));
        Assert.Equal(["c", "d", "e"], queue.QueuedTests.ToArray());
    }

    [Fact]
    public void A_retry_given_back_is_the_same_attempt_ahead_of_the_batches_even_after_a_stop()
    {
        var queue = new BatchQueue([B(0, "a"), B(1, "b")]) { Slots = 2 };
        queue.Take(0);
        queue.Take(1);
        queue.Finish(0);
        queue.Retry("a", 0, 1, 0);
        queue.Stop();
        Assert.Null(queue.Yield(1, Reported()));
        Assert.Equal(1, queue.NotRunByStop);
        Assert.Equal(1, queue.Take(1)!.Attempt);

        var again = queue.Yield(1, Reported())!;

        Assert.Equal((WorkKind.Retry, 1, 0), (again.Kind, again.Attempt, again.AvoidSlot));
        Assert.False(queue.Finished);
    }

    [Fact]
    public void With_no_slots_nothing_is_taken_and_the_run_is_not_over()
    {
        var queue = new BatchQueue([B(0, "a")]) { Slots = 0 };

        Assert.Null(queue.Take(0));
        Assert.False(queue.Finished);
    }

    [Fact]
    public void With_one_slot_the_remainder_runs_in_the_same_slot_again()
    {
        var queue = new BatchQueue([B(0, "a", "b")]) { Slots = 1 };
        queue.Take(0);
        queue.Void(0, Reported(), Now);

        Assert.Equal(["a", "b"], queue.Take(0)!.Ids.ToArray());
    }

    [Fact]
    public void A_test_voided_three_times_is_given_up_never_failed()
    {
        var queue = new BatchQueue([B(0, "a")], new VoidLimits(3, 99, TimeSpan.FromMinutes(10))) { Slots = 1 };
        for (var i = 0; i < 2; i++)
        {
            queue.Take(0);
            Assert.NotNull(queue.Void(0, Reported(), Now.AddMinutes(i)).Requeued);
        }
        queue.Take(0);

        var last = queue.Void(0, Reported(), Now.AddMinutes(2));

        Assert.Null(last.Requeued);
        Assert.Equal(["a"], last.GivenUp.ToArray());
        Assert.Equal(["a"], queue.GivenUp.ToArray());
        Assert.True(queue.Finished);
    }

    [Fact]
    public void Voids_close_together_drain_the_box_and_what_runs_still_finishes()
    {
        var queue = new BatchQueue([B(0, "a"), B(1, "b"), B(2, "c"), B(3, "d")], new VoidLimits(9, 2, TimeSpan.FromMinutes(10))) { Slots = 3 };
        queue.Take(0);
        queue.Take(1);
        queue.Take(2);

        Assert.False(queue.Void(0, Reported(), Now).Drained);
        Assert.True(queue.Void(1, Reported(), Now.AddMinutes(9)).Drained);

        Assert.Null(queue.Take(0));
        Assert.False(queue.Finished);
        queue.Finish(2);
        Assert.True(queue.Finished);
        Assert.Equal(["a", "b", "d"], queue.QueuedTests.Order().ToArray());
    }

    [Fact]
    public void Voids_far_apart_do_not_drain_it()
    {
        var queue = new BatchQueue([B(0, "a"), B(1, "b")], new VoidLimits(9, 2, TimeSpan.FromMinutes(10))) { Slots = 1 };
        queue.Take(0);
        queue.Void(0, Reported(), Now);
        queue.Take(0);

        Assert.False(queue.Void(0, Reported(), Now.AddMinutes(11)).Drained);
    }

    [Fact]
    public void A_retry_goes_ahead_of_the_batches_and_avoids_the_slot_that_failed_it()
    {
        var queue = new BatchQueue([B(0, "a"), B(1, "b"), B(2, "c")]) { Slots = 2 };
        queue.Take(0);
        queue.Take(1);
        queue.Finish(0);

        queue.Retry("a", 0, 1, failedInSlot: 0);

        Assert.Equal(["c"], queue.Take(0)!.Ids.ToArray());
        queue.Finish(1);
        var retry = queue.Take(1)!;
        Assert.Equal(WorkKind.Retry, retry.Kind);
        Assert.Equal(["a"], retry.Ids.ToArray());
    }

    [Fact]
    public void Fail_fast_drops_the_queued_batches_but_keeps_the_retries()
    {
        var queue = new BatchQueue([B(0, "a"), B(1, "b", "c"), B(2, "d")]) { Slots = 1 };
        queue.Take(0);
        queue.Finish(0);
        queue.Retry("a", 0, 1, 0);

        Assert.Equal(3, queue.Stop());

        Assert.Equal(["a"], queue.Take(0)!.Ids.ToArray());
        queue.Finish(0);
        Assert.True(queue.Finished);
        Assert.Equal(3, queue.NotRunByStop);
    }

    [Fact]
    public void A_batch_voided_after_fail_fast_is_not_requeued_and_counts_as_not_run()
    {
        var queue = new BatchQueue([B(0, "a", "b"), B(1, "c")]) { Slots = 1 };
        queue.Take(0);
        queue.Stop();

        var result = queue.Void(0, Reported("a"), Now);

        Assert.Null(result.Requeued);
        Assert.Equal(2, queue.NotRunByStop);
        Assert.True(queue.Finished);
    }

    [Fact]
    public void Narrowing_the_slots_lets_a_busy_slot_finish_and_take_nothing_more()
    {
        var queue = new BatchQueue([B(0, "a"), B(1, "b"), B(2, "c")]) { Slots = 2 };
        queue.Take(0);
        queue.Take(1);

        queue.Slots = 1;
        queue.Finish(1);

        Assert.Null(queue.Take(1));
        queue.Finish(0);
        Assert.Equal(["c"], queue.Take(0)!.Ids.ToArray());
    }

    // A batch of one test measured to use this much, of the group named like it unless another is given.
    private static Batch Measured(int index, string id, double cores, int memMb = 100, string? group = null, bool alone = false) =>
        new(index, Bucket.Rest, [new ScheduledTest(new DriverTest(id, Group: group ?? id), Bucket.Rest, 0.1, 1) { Cores = cores, MemMb = memMb }], 1)
        {
            Alone = alone,
            Holds = [group ?? id],
        };

    // Every slot is asked once, as a tier's loop does.
    private static string[] TakeAll(BatchQueue queue) =>
        [.. Enumerable.Range(0, queue.Slots).Select(queue.Take).OfType<WorkItem>().SelectMany(w => w.Ids)];

    [Fact]
    public void Batches_that_mostly_wait_overlap_and_computing_ones_never_book_more_than_the_cores()
    {
        var queue = new BatchQueue([Measured(0, "c1", 1.5), Measured(1, "c2", 1.5), Measured(2, "c3", 1.5), Measured(3, "w1", 0.05), Measured(4, "w2", 0.05), Measured(5, "w3", 0.05)])
        {
            Slots = SlotCount.Max, Room = new Room(4, 8192, false),
        };

        Assert.Equal(["c1", "c2", "w1", "w2", "w3"], TakeAll(queue));   // the third would make 4.5 cores
        Assert.Equal(3.3, queue.Booked.Running.Cores, 3);
        queue.Finish(0);
        Assert.Equal(["c3"], TakeAll(queue));
    }

    [Fact]
    public void Waiting_batches_overlap_up_to_the_memory()
    {
        var queue = new BatchQueue([.. Enumerable.Range(0, 6).Select(i => Measured(i, $"w{i}", 0.05, memMb: 300))]) { Slots = SlotCount.Max, Room = new Room(4, 1000, false) };

        Assert.Equal(["w0", "w1", "w2"], TakeAll(queue));
    }

    [Fact]
    public void A_batch_larger_than_the_room_runs_when_nothing_else_does()
    {
        var queue = new BatchQueue([Measured(0, "small", 1), Measured(1, "large", 9)]) { Slots = SlotCount.Max, Room = new Room(4, 1000, false) };

        Assert.Equal(["small"], TakeAll(queue));
        queue.Finish(0);
        Assert.Equal(["large"], TakeAll(queue));
    }

    [Fact]
    public void Nothing_runs_beside_a_batch_that_needs_the_machine_alone()
    {
        var queue = new BatchQueue([Measured(0, "a", 0.1), Measured(1, "solo", 0.1, alone: true), Measured(2, "b", 0.1)]) { Slots = 8 };

        Assert.Equal(["a", "b"], TakeAll(queue));
        queue.Finish(0);
        Assert.Empty(TakeAll(queue));
        queue.Finish(1);
        Assert.Equal(["solo"], TakeAll(queue));
        queue.Retry("a", batch: 0, attempt: 1, failedInSlot: 0);
        Assert.Empty(TakeAll(queue));
    }

    [Fact]
    public void Two_parts_of_one_group_never_run_at_once_nor_does_a_retry_beside_the_other_part()
    {
        var queue = new BatchQueue([Measured(0, "quick", 0.1, group: "pkg"), Measured(1, "slow", 0.1, group: "pkg"), Measured(2, "other", 0.1)]) { Slots = 8 };

        Assert.Equal(["quick", "other"], TakeAll(queue));
        queue.Finish(0);
        queue.Retry("quick", batch: 0, attempt: 1, failedInSlot: 0);
        Assert.Equal(["quick"], TakeAll(queue));   // in another slot, and not behind the slow part
        queue.Finish(2);
        Assert.Equal(["slow"], TakeAll(queue));
    }

    [Fact]
    public void When_the_room_shrinks_the_first_batches_stay_and_those_past_it_are_named()
    {
        var queue = new BatchQueue([Measured(0, "a", 1), Measured(1, "b", 1), Measured(2, "c", 1)]) { Slots = 8, Room = new Room(4, 8192, false) };
        TakeAll(queue);
        Assert.Empty(queue.Past);

        queue.Room = new Room(2, null, true);

        Assert.Equal([2], queue.Past.ToArray());
    }
}
