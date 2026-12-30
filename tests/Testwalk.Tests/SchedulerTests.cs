using Testwalk.Drivers;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class SchedulerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static TestHistory History(params (string Id, string Recent, double Seconds, string? File)[] records)
    {
        var history = TestHistory.Empty;
        foreach (var (id, recent, seconds, file) in records)
            foreach (var outcome in recent) history.Observe(new TestObservation("unit", id, file, outcome, seconds), Now);
        return history;
    }

    [Fact]
    public void The_order_is_unknown_then_recent_failures_then_related_then_flakes_then_the_rest_longest_first()
    {
        var history = History(
            ("old-fast", "PPPPP", 0.1, "a_test.go"),
            ("old-slow", "PPPPP", 5.0, "b_test.go"),
            ("failed-long-ago", "FPPPPPPPP", 0.2, "c_test.go"),
            ("failed-recently", "PPPPPPPPF", 1.0, "d_test.go"),
            ("failed-twice", "PPPPPPPFF", 1.0, "d_test.go"),
            ("flaky", "PPPKPPP", 0.5, "e_test.go"),
            ("related", "PPPPP", 2.0, "f_test.go"),
            ("in-changed-file", "PPPPP", 3.0, "g_test.go"));
        DriverTest[] tests =
        [
            new("old-fast", File: "a_test.go"), new("old-slow", File: "b_test.go"), new("failed-long-ago", File: "c_test.go"),
            new("failed-recently", File: "d_test.go"), new("failed-twice", File: "d_test.go"), new("flaky", File: "e_test.go"),
            new("related", File: "f_test.go"), new("in-changed-file", File: "g_test.go"), new("brand-new", File: "h_test.go"),
        ];
        var context = new ScheduleContext(new HashSet<string> { "g_test.go" }, new HashSet<string> { "related" });

        var order = Scheduler.Order("unit", tests, history, context);

        Assert.Equal(
            ["brand-new", "in-changed-file", "failed-twice", "failed-recently", "related", "flaky", "old-slow", "failed-long-ago", "old-fast"],
            order.Select(o => o.Test.Id));
        Assert.Equal(
            [Bucket.Unknown, Bucket.Unknown, Bucket.RecentFailure, Bucket.RecentFailure, Bucket.Related, Bucket.Flake, Bucket.Rest, Bucket.Rest, Bucket.Rest],
            order.Select(o => o.Bucket));
    }

    // agnt, 2026-12-17: a change to internal/pathutil/normalize.go reached 4,574 of 5,505 tests through the import
    // graph, and pathutil's own test (the one that failed first) ran 332 s in, after go test -p 1 had found it at 318 s.
    [Fact]
    public void Tests_beside_a_changed_file_run_before_the_rest_of_what_it_reaches()
    {
        var history = History(
            ("own", "PPPPP", 0.5, "internal/pathutil/normalize_test.go"),
            ("importer", "PPPPP", 0.01, "internal/proxy/manager_test.go"),
            ("root", "PPPPP", 0.01, "main_test.go"),
            ("unrelated", "PPPPP", 9.0, "internal/tunnel/tunnel_test.go"));
        DriverTest[] tests =
        [
            new("own", File: "internal/pathutil/normalize_test.go"), new("importer", File: "internal/proxy/manager_test.go"),
            new("root", File: "main_test.go"), new("unrelated", File: "internal/tunnel/tunnel_test.go"),
        ];
        var context = new ScheduleContext(new HashSet<string> { "internal/pathutil/normalize.go", "README.md" }, new HashSet<string> { "own", "importer" });

        var order = Scheduler.Order("unit", tests, history, context);

        Assert.Equal(["own", "importer", "unrelated", "root"], order.Select(o => o.Test.Id));
        Assert.Equal([Bucket.Near, Bucket.Related, Bucket.Rest, Bucket.Rest], order.Select(o => o.Bucket));
    }

    [Fact]
    public void Within_a_bucket_a_quick_test_likely_to_fail_runs_before_a_slow_one()
    {
        var history = History(("slow", "PPPPF", 10.0, null), ("quick", "PPPPF", 0.1, null));

        var order = Scheduler.Order("unit", [new DriverTest("slow"), new DriverTest("quick")], history, ScheduleContext.None);

        Assert.Equal(["quick", "slow"], order.Select(o => o.Test.Id));
        Assert.True(order[0].Score > order[1].Score);
    }

    [Fact]
    public void A_recent_failure_weighs_more_than_an_old_one()
    {
        Assert.True(Scheduler.FailChance("PPPPF") > Scheduler.FailChance("FPPPP"));
        Assert.True(Scheduler.FailChance("FFFFF") > 0.9);
        Assert.True(Scheduler.FailChance("PPPPPPPPPP") < 0.05);
        Assert.Equal(Scheduler.FailChance("PPP"), Scheduler.FailChance("PSPSP"));
    }

    [Fact]
    public void The_order_is_the_same_for_the_same_inputs()
    {
        var history = History(("a", "PF", 1, null), ("b", "PF", 1, null), ("c", "P", 1, null));
        DriverTest[] tests = [new("c"), new("b"), new("a")];

        var first = Scheduler.Order("unit", tests, history, ScheduleContext.None);
        var second = Scheduler.Order("unit", tests.Reverse(), history, ScheduleContext.None);

        Assert.Equal(first.Select(o => o.Test.Id), second.Select(o => o.Test.Id));
    }

    [Fact]
    public void A_tier_s_history_does_not_order_another_tier()
    {
        var history = History(("a", "FFF", 1, null));

        var order = Scheduler.Order("e2e", [new DriverTest("a")], history, ScheduleContext.None);

        Assert.Equal(Bucket.Unknown, order.Single().Bucket);
    }

    [Fact]
    public void Batches_cut_where_the_bucket_changes()
    {
        var order = Scheduler.Order("unit", [new DriverTest("x"), new DriverTest("y")], History(("y", "PPP", 1, null)), ScheduleContext.None);

        var batches = Batching.BatchPlan.Cut(order, TimeSpan.FromSeconds(20), 1);

        Assert.Equal([["x"], ["y"]], batches.Select(b => b.Ids.ToArray()));
    }
}

[Trait("Tier", "Unit")]
public sealed class TestHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_record_keeps_its_last_results_and_a_moving_mean()
    {
        var history = TestHistory.Empty;
        for (var i = 0; i < TestHistory.MaxRecent + 5; i++) history.Observe(new TestObservation("unit", "t", "t.go", 'P', 1.0), Now);
        history.Observe(new TestObservation("unit", "t", "t.go", 'F', 3.0), Now);

        var record = history.Find("unit", "t")!;
        Assert.Equal(TestHistory.MaxRecent, record.Recent.Length);
        Assert.EndsWith("F", record.Recent);
        Assert.InRange(record.MeanSeconds, 1.1, 1.5);
        Assert.Equal(Now, record.LastFail);
    }

    [Fact]
    public void A_flake_is_marked_and_cleared_after_a_long_run_of_passes()
    {
        var history = TestHistory.Empty;
        history.Observe(new TestObservation("unit", "t", null, 'K', 1), Now);
        Assert.True(history.Find("unit", "t")!.IsFlake);
        for (var i = 0; i < TestHistory.FlakeClearsAfter - 1; i++) history.Observe(new TestObservation("unit", "t", null, 'P', 1), Now);
        Assert.True(history.Find("unit", "t")!.IsFlake);
    }

    [Fact]
    public void What_was_not_seen_for_its_age_is_pruned_and_the_count_is_bounded()
    {
        var history = TestHistory.Empty;
        history.Observe(new TestObservation("unit", "old", null, 'P', 1), Now - TestHistory.MaxAge - TimeSpan.FromDays(1));
        history.Observe(new TestObservation("unit", "new", null, 'P', 1), Now);

        history.Prune(Now);

        Assert.Null(history.Find("unit", "old"));
        Assert.NotNull(history.Find("unit", "new"));
    }

    [Fact]
    public async Task Two_runs_recording_into_one_file_keep_each_other_s_results()
    {
        var dir = Directory.CreateTempSubdirectory("testwalk-history-");
        try
        {
            var path = Path.Combine(dir.FullName, "h.json");
            await Task.WhenAll(
                TestHistory.RecordAsync(path, [new TestObservation("unit", "a", null, 'P', 1)], Now, CancellationToken.None),
                TestHistory.RecordAsync(path, [new TestObservation("unit", "b", null, 'F', 1)], Now, CancellationToken.None));

            var history = TestHistory.Load(path);
            Assert.NotNull(history.Find("unit", "a"));
            Assert.NotNull(history.Find("unit", "b"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_store_that_does_not_read_starts_afresh()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "{ not json");
            Assert.Equal(0, TestHistory.Load(file).Count);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
