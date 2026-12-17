using Statewalk.Seams;

namespace Jobs;

public enum Completion { Completed, Cancelled }

public enum Cancellation { Cancelled, AlreadyFinished }

/// <summary>The worker's side: it finished a job's work and records the result.</summary>
public sealed class Worker(JobStore store)
{
    public Completion Complete(string id, string result)
    {
        var job = store.Get(id);
        if (job.State != JobState.Running) return Completion.Cancelled; // cancelled while it worked: drop the result
        Seams.At("complete.read");
        return store.Save(job with { State = JobState.Completed, Result = result }) ? Completion.Completed : Completion.Cancelled;
    }
}

/// <summary>The API's side: a person pressed Cancel on a running job.</summary>
public sealed class Canceller(JobStore store)
{
    public Cancellation Cancel(string id)
    {
        var job = store.Get(id);
        if (job.State != JobState.Running) return Cancellation.AlreadyFinished;
        Seams.At("cancel.read");
        return store.Save(job with { State = JobState.Cancelled }) ? Cancellation.Cancelled : Cancellation.AlreadyFinished;
    }
}
