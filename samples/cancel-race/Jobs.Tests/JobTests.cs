using Statewalk.Seams;

namespace Jobs.Tests;

public sealed class JobTests
{
    [Fact]
    public void Completing_a_running_job_records_its_result()
    {
        var store = new JobStore();
        store.Start("j1");

        Assert.Equal(Completion.Completed, new Worker(store).Complete("j1", "42 rows"));
        Assert.Equal(JobState.Completed, store.Get("j1").State);
        Assert.Equal("42 rows", store.Get("j1").Result);
    }

    [Fact]
    public void Cancelling_a_running_job_cancels_it()
    {
        var store = new JobStore();
        store.Start("j1");

        Assert.Equal(Cancellation.Cancelled, new Canceller(store).Cancel("j1"));
        Assert.Equal(JobState.Cancelled, store.Get("j1").State);
    }

    [Fact]
    public void A_cancelled_job_drops_the_result_that_comes_in_after()
    {
        var store = new JobStore();
        store.Start("j1");
        new Canceller(store).Cancel("j1");

        Assert.Equal(Completion.Cancelled, new Worker(store).Complete("j1", "42 rows"));
        Assert.Equal(JobState.Cancelled, store.Get("j1").State);
    }

    [Fact]
    public void Cancelling_a_finished_job_says_it_already_finished()
    {
        var store = new JobStore();
        store.Start("j1");
        new Worker(store).Complete("j1", "42 rows");

        Assert.Equal(Cancellation.AlreadyFinished, new Canceller(store).Cancel("j1"));
        Assert.Equal(JobState.Completed, store.Get("j1").State);
    }

    [Fact]
    public void A_normal_build_carries_no_pause_point() =>
        SeamsAbsence.Assert(typeof(JobStore).Assembly.Location, ["complete.read", "cancel.read"]);
}
