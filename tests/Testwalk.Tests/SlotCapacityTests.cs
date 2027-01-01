using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Testwalk.Batching;

namespace Testwalk.Tests;

/// <summary>Where the slots come from: a configured count, half the cores, the tman run testwalk is in, or one hold it takes for itself.</summary>
[Trait("Tier", "Unit")]
public sealed class SlotCapacityTests
{
    private sealed class FakeTman : ITman
    {
        public string List = """{"runs":[]}""";
        public string Queue = """{"queues":[{"name":"default","free":{"cores":9,"memMb":40000},"probe":{"admitsNow":true}}]}""";
        public bool Admit = true;
        public readonly List<(double Cores, int MemMb)> Holds = [];
        public readonly List<string> Released = [];

        public Task<JsonElement?> ListAsync(CancellationToken ct) => Task.FromResult<JsonElement?>(JsonDocument.Parse(List).RootElement);

        public Task<JsonElement?> QueueAsync(string queue, double cores, int memMb, CancellationToken ct) =>
            Task.FromResult<JsonElement?>(JsonDocument.Parse(Queue).RootElement);

        public Task<string?> HoldAsync(string queue, double cores, int memMb, int pid, IReadOnlyDictionary<string, string> labels, TimeSpan wait, CancellationToken ct)
        {
            if (!Admit) return Task.FromResult<string?>(null);
            Holds.Add((cores, memMb));
            return Task.FromResult<string?>($"h{Holds.Count}");
        }

        public Task ReleaseAsync(string id, CancellationToken ct)
        {
            Released.Add(id);
            return Task.CompletedTask;
        }
    }

    private static readonly Dictionary<string, string> Labels = new() { ["testwalk.run"] = "r" };

    private static Task<ISlotCapacity> Open(int? configured, FakeTman? tman, string? runId = null, TimeProvider? time = null) =>
        TmanCapacity.OpenAsync(configured, name => name == "TMAN_RUN_ID" ? runId : null, tman, 16, Labels, _ => Task.CompletedTask, time,
            CancellationToken.None);

    [Fact]
    public async Task Without_tman_it_is_the_configured_count_or_half_the_cores()
    {
        await using var configured = await Open(3, null);
        await using var cores = await Open(null, null);

        Assert.Equal(3, configured.Plan.Slots);
        Assert.Equal(8, cores.Plan.Slots);
        Assert.Contains("16 cores", cores.Plan.Why);
        Assert.Null(configured.Room);   // a count that was asked for is a count, whatever the batches use
        Assert.Equal(16, cores.Room!.Cores);
    }

    [Fact]
    public async Task Under_a_tman_run_the_slots_fit_what_the_admitted_run_holds_and_nothing_is_booked()
    {
        var tman = new FakeTman
        {
            List = """{"runs":[{"id":"child","parentId":"top"},{"id":"top","admittedCores":6,"admittedMemMb":2048}]}""",
        };

        await using var capacity = await Open(null, tman, runId: "child");

        Assert.Equal(2, capacity.Plan.Slots);   // memory is the tighter: 2048 MB, 1024 a slot
        Assert.Contains("holds 6 cores, 2048 MB", capacity.Plan.Why);
        Assert.Equal(((double?)6, (double?)2048), (capacity.Room!.Cores, capacity.Room.MemMb));
        Assert.Empty(tman.Holds);
    }

    [Fact]
    public async Task Under_a_tman_run_with_no_booking_it_falls_back_to_half_the_cores()
    {
        await using var capacity = await Open(null, new FakeTman(), runId: "nowhere");

        Assert.Equal(8, capacity.Plan.Slots);
        Assert.Contains("shows no booking", capacity.Plan.Why);
    }

    [Fact]
    public async Task On_its_own_beside_tman_it_takes_one_hold_sized_to_the_free_room_and_releases_it()
    {
        var tman = new FakeTman();

        await using (var capacity = await Open(null, tman))
        {
            Assert.Equal(4, capacity.Plan.Slots);   // 9 free cores fit 4 slots of 2
            Assert.Equal([(8.0, 4096)], tman.Holds);
        }

        Assert.Equal(["h1"], tman.Released);
    }

    [Fact]
    public async Task A_configured_count_is_booked_as_one_hold_of_that_size()
    {
        var tman = new FakeTman();

        await using var capacity = await Open(2, tman);

        Assert.Equal(2, capacity.Plan.Slots);
        Assert.Equal([(4.0, 2048)], tman.Holds);
    }

    [Fact]
    public async Task A_hold_tman_does_not_admit_leaves_the_standalone_count()
    {
        await using var capacity = await Open(null, new FakeTman { Admit = false });

        Assert.Equal(8, capacity.Plan.Slots);
        Assert.Contains("tman admitted no hold", capacity.Plan.Why);
    }

    [Fact]
    public async Task Between_waves_it_widens_by_a_slot_when_work_waits_and_the_queue_admits_it_then_narrows_as_the_work_runs_out()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var tman = new FakeTman { Queue = """{"queues":[{"name":"default","free":{"cores":2,"memMb":1024},"probe":{"admitsNow":true}}]}""" };
        await using var capacity = await Open(null, tman, time: time);
        Assert.Equal(1, capacity.Plan.Slots);

        // Not yet: the capacity is looked at again only every so often.
        Assert.Equal(1, await capacity.AdjustAsync(queued: 5, running: 1, CancellationToken.None));
        time.Advance(TmanCapacity.AdjustEvery);
        Assert.Equal(2, await capacity.AdjustAsync(queued: 5, running: 1, CancellationToken.None));
        Assert.Equal(2, tman.Holds.Count);

        Assert.Equal(1, await capacity.AdjustAsync(queued: 0, running: 1, CancellationToken.None));
        Assert.Equal(["h2"], tman.Released);
    }

    [Fact]
    public async Task It_does_not_widen_when_the_queue_would_not_admit_a_slot_now()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var tman = new FakeTman { Queue = """{"queues":[{"name":"default","free":{"cores":2,"memMb":1024},"probe":{"admitsNow":false}}]}""" };
        await using var capacity = await Open(null, tman, time: time);
        time.Advance(TmanCapacity.AdjustEvery);

        Assert.Equal(1, await capacity.AdjustAsync(queued: 5, running: 1, CancellationToken.None));
        Assert.Single(tman.Holds);
    }

    [Fact]
    public async Task Under_a_tman_run_whose_grant_grows_the_slots_widen_between_waves_and_never_narrow()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var tman = new FakeTman { List = """{"runs":[{"id":"run","admittedCores":4,"admittedMemMb":8192}]}""" };
        await using var capacity = await Open(null, tman, runId: "run", time: time);
        Assert.Equal(2, capacity.Plan.Slots);

        tman.List = """{"runs":[{"id":"run","admittedCores":8,"admittedMemMb":8192}]}""";
        Assert.Equal(2, await capacity.AdjustAsync(queued: 5, running: 2, CancellationToken.None));
        time.Advance(TmanCapacity.AdjustEvery);
        Assert.Equal(4, await capacity.AdjustAsync(queued: 5, running: 2, CancellationToken.None));

        tman.List = """{"runs":[{"id":"run","admittedCores":2,"admittedMemMb":8192}]}""";
        time.Advance(TmanCapacity.AdjustEvery);
        Assert.Equal(4, await capacity.AdjustAsync(queued: 5, running: 4, CancellationToken.None));
        Assert.Empty(tman.Holds);
    }

    [Fact]
    public void A_models_slot_counts_one_core_where_a_driver_batch_counts_two()
    {
        Assert.Equal(1, TmanCapacity.FitSlots(3, 4096));
        Assert.Equal(3, TmanCapacity.FitSlots(3, 4096, SlotCost.Model));
        Assert.Equal(2, TmanCapacity.FitSlots(3, 2048, SlotCost.Model));   // memory is the tighter
        Assert.Equal(new SlotPlan(6, "6 cores, 1 a slot"), SlotCount.Resolve(null, 6, SlotCost.Model));
    }
}
