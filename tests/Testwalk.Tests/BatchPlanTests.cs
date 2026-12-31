using System.Collections.Immutable;
using Testwalk.Batching;
using Testwalk.Drivers;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

/// <summary>Cutting a failure-first order into batches of about a target duration.</summary>
[Trait("Tier", "Unit")]
public sealed class BatchPlanTests
{
    private static readonly TimeSpan Twenty = TimeSpan.FromSeconds(20);

    private static ScheduledTest T(string id, double seconds, Bucket bucket = Bucket.Rest, string? group = null, bool known = true, bool splits = false) =>
        new(new DriverTest(id, Group: group, Splits: splits), bucket, 0.1, seconds) { Known = known };

    private static string[][] Ids(ImmutableArray<Batch> batches) => [.. batches.Select(b => b.Ids.ToArray())];

    [Fact]
    public void Short_tests_share_a_batch_until_it_reaches_the_target()
    {
        var order = ImmutableArray.Create(T("a", 8), T("b", 8), T("c", 8), T("d", 8), T("e", 1));

        var batches = BatchPlan.Cut(order, Twenty, 1);

        Assert.Equal([["a", "b"], ["c", "d", "e"]], Ids(batches));
        Assert.Equal([16, 17], batches.Select(b => b.Seconds));
    }

    [Fact]
    public void A_bucket_boundary_ends_a_batch_so_the_early_bucket_reports_first()
    {
        var order = ImmutableArray.Create(T("failed", 0.1, Bucket.RecentFailure), T("rest1", 0.1), T("rest2", 0.1));

        var batches = BatchPlan.Cut(order, Twenty, 1);

        Assert.Equal([["failed"], ["rest1", "rest2"]], Ids(batches));
        Assert.Equal([Bucket.RecentFailure, Bucket.Rest], batches.Select(b => b.Bucket));
    }

    [Fact]
    public void A_group_is_never_split_and_joins_the_batch_where_its_first_test_falls()
    {
        // The class's second test is far down the order; it still runs with the first, in the first batch.
        var order = ImmutableArray.Create(T("C.likely", 0.1, Bucket.RecentFailure, "C"), T("D.one", 0.1, Bucket.RecentFailure, "D"),
            T("E.one", 0.1, group: "E"), T("C.other", 0.1, group: "C"));

        var batches = BatchPlan.Cut(order, Twenty, 1);

        Assert.Equal([["C.likely", "C.other", "D.one"], ["E.one"]], Ids(batches));
    }

    // A test of a group that may be cut, as the Go driver's packages may.
    private static ScheduledTest P(string id, double seconds, Bucket bucket = Bucket.Near, bool known = true) =>
        T(id, seconds, bucket, id[..id.IndexOf('.')], known, splits: true);

    [Fact]
    public void A_group_that_splits_runs_its_quick_tests_ahead_of_every_slow_one()
    {
        var order = ImmutableArray.Create(P("a.quick", 0.01), P("b.quick", 0.01), P("b.edge", 0.1), P("a.slow", 6), P("b.slow", 30));

        Assert.Equal([["a.quick", "b.quick", "b.edge", "a.slow"], ["b.slow"]], Ids(BatchPlan.Cut(order, Twenty, 1)));
    }

    [Fact]
    public void The_two_parts_of_a_group_never_follow_each_other_in_one_batch()
    {
        var order = ImmutableArray.Create(P("a.quick", 0.01), P("a.slow", 6), P("b.quick", 0.01));

        Assert.Equal([["a.quick"], ["a.slow", "b.quick"]], Ids(BatchPlan.Cut(order, Twenty, 1)));
    }

    [Fact]
    public void A_group_stays_whole_when_its_driver_does_not_say_it_splits()
    {
        var order = ImmutableArray.Create(T("C.quick", 0.01, Bucket.Near, "C"), T("D.quick", 0.01, Bucket.Near, "D"), T("C.slow", 30, Bucket.Near, "C"));

        Assert.Equal([["C.quick", "C.slow"], ["D.quick"]], Ids(BatchPlan.Cut(order, Twenty, 1)));
    }

    [Fact]
    public void A_group_whose_slow_tests_do_not_repay_a_start_stays_whole()
    {
        var order = ImmutableArray.Create(P("a.quick", 0.01), P("b.quick", 0.01), P("a.slow", BatchPlan.WorthAStart - 1));

        Assert.Equal([["a.quick", "a.slow", "b.quick"]], Ids(BatchPlan.Cut(order, Twenty, 1)));
    }

    [Fact]
    public void A_group_with_no_likely_failure_stays_whole()
    {
        var order = ImmutableArray.Create(P("a.slow", 30, Bucket.Rest), P("b.slow", 25, Bucket.Rest), P("a.quick", 0.01, Bucket.Rest));

        Assert.Equal([["a.slow", "a.quick"], ["b.slow"]], Ids(BatchPlan.Cut(order, Twenty, 1)));
    }

    [Fact]
    public void A_new_or_failing_slow_test_does_not_pull_its_groups_slow_tests_to_the_front()
    {
        var order = ImmutableArray.Create(P("a.new", 1, Bucket.Unknown, known: false), P("b.failed", 2, Bucket.RecentFailure),
            P("a.quick", 0.01), P("c.quick", 0.01), P("a.slow", 6), P("b.slow", 7));

        Assert.Equal([["a.new", "a.quick"], ["b.failed"], ["c.quick", "a.slow", "b.slow"]], Ids(BatchPlan.Cut(order, Twenty, 1)));
    }

    [Theory]
    [InlineData(Bucket.Related)]
    [InlineData(Bucket.Rest)]
    public void The_slow_tests_of_a_group_with_a_new_test_run_with_the_near_ones(Bucket slow)
    {
        var order = ImmutableArray.Create(P("a.new", 1, Bucket.Unknown, known: false), P("b.quick", 0.01), P("b.slow", 6),
            P("c.quick", 0.01, Bucket.Related), P("d.slow", 9, slow), P("a.slow", 8, slow));

        var batches = BatchPlan.Cut(order, Twenty, 1);

        Assert.Equal([["a.new"], ["b.quick"], ["b.slow", "a.slow"]], Ids(batches)[..3]);
        Assert.Equal(Bucket.Near, batches[2].Bucket);
        Assert.Equal(order.Length, batches.Sum(b => b.Tests.Length));
    }

    [Fact]
    public void A_first_run_cuts_no_group()
    {
        var order = ImmutableArray.Create(P("a.one", 1, Bucket.Unknown, known: false), P("b.one", 1, Bucket.Unknown, known: false), P("a.two", 1, Bucket.Unknown, known: false));

        Assert.Equal([["a.one", "a.two"], ["b.one"]], Ids(BatchPlan.Cut(order, Twenty, 1)));
    }

    [Fact]
    public void A_group_longer_than_the_target_is_a_batch_of_its_own()
    {
        var order = ImmutableArray.Create(T("a", 1), T("Big.x", 30, group: "Big"), T("Big.y", 6, group: "Big"), T("b", 1));

        var batches = BatchPlan.Cut(order, Twenty, 1);

        Assert.Equal([["a"], ["Big.x", "Big.y"], ["b"]], Ids(batches));
    }

    [Fact]
    public void A_test_the_history_never_timed_counts_as_long()
    {
        var order = ImmutableArray.Create(T("new1", 1, Bucket.Unknown, known: false), T("new2", 1, Bucket.Unknown, known: false),
            T("old", 0.1, Bucket.Unknown));

        var batches = BatchPlan.Cut(order, Twenty, 1);

        Assert.Equal([["new1"], ["new2"], ["old"]], Ids(batches));
    }

    [Fact]
    public void A_first_run_spreads_its_untimed_tests_over_a_few_batches_a_slot()
    {
        var order = Enumerable.Range(0, 800).Select(i => T($"C{i / 10}.t{i}", 1, Bucket.Rest, $"C{i / 10}", known: false)).ToImmutableArray();

        Assert.Equal(4, BatchPlan.Cut(order, Twenty, 1).Length);
        Assert.Equal(16, BatchPlan.Cut(order, Twenty, 4).Length);
    }

    [Fact]
    public void A_long_tier_without_a_target_is_cut_into_a_few_batches_a_slot()
    {
        var order = Enumerable.Range(0, 800).Select(i => T($"t{i}", 1)).ToImmutableArray();

        Assert.Equal(TimeSpan.FromSeconds(100), BatchPlan.TargetFor(order, 2));
        Assert.Equal(8, BatchPlan.Cut(order, BatchPlan.TargetFor(order, 2), 2).Length);
        Assert.Equal(BatchPlan.DefaultTarget, BatchPlan.TargetFor(order[..30], 2));
    }

    [Fact]
    public void The_cut_keeps_the_order_and_every_test_once()
    {
        var order = Enumerable.Range(0, 500).Select(i => T($"t{i}", i % 7 * 0.9, i < 40 ? Bucket.Unknown : Bucket.Rest, i % 3 == 0 ? $"g{i % 11}" : null, splits: i % 2 == 0))
            .ToImmutableArray();

        var batches = BatchPlan.Cut(order, Twenty, 1);

        var flat = batches.SelectMany(b => b.Ids).ToArray();
        Assert.Equal(order.Select(o => o.Test.Id).Order(), flat.Order());
        Assert.Equal(Enumerable.Range(0, batches.Length), batches.Select(b => b.Index));
        // The first test of each batch comes after the first test of the batch before it in the order.
        var position = order.Select((o, i) => (o.Test.Id, i)).ToDictionary(p => p.Id, p => p.i);
        Assert.Equal(batches.Select(b => position[b.Ids[0]]).Order(), batches.Select(b => position[b.Ids[0]]));
    }

    [Fact]
    public void A_shorter_target_cuts_more_batches()
    {
        var order = Enumerable.Range(0, 40).Select(i => T($"t{i}", 1)).ToImmutableArray();

        Assert.Equal(2, BatchPlan.Cut(order, Twenty, 1).Length);
        Assert.Equal(8, BatchPlan.Cut(order, TimeSpan.FromSeconds(5), 1).Length);
    }
}
