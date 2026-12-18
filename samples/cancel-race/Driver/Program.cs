using Jobs;
using Statewalk.Driver;
using Statewalk.Seams;

// The adapter between race.kdl and the Jobs code. Each side of the race runs as its own actor; its read is "run until
// the pause point after the read", its save is "let it go and wait for its answer". So each interleaving the model
// names happens in the real code, exactly, every run.
if (!SeamsCompiledIn())
{
    Console.Error.WriteLine("the driver needs the Jobs code built with its pause points: dotnet run -c Seams");
    return 2;
}
return await DriverHost.RunAsync(new RaceDriver());

static bool SeamsCompiledIn() => SeamsAbsence.Findings(typeof(JobStore).Assembly.Location).Count > 0;

sealed class RaceDriver : IDriverHandler
{
    // The pause point after each side's read, by the model's instance name.
    private static readonly Dictionary<string, string> Points = new() { ["worker"] = "complete.read", ["canceller"] = "cancel.read" };

    private JobStore _store = new();
    private SeamControl _seams = new();
    private readonly Dictionary<string, Task<string>> _sides = new(); // each side's work, once it has read

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "cancel-race", Adapters = ["api"] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        _seams.Dispose();
        _seams = new SeamControl();
        _store = new JobStore();
        _store.Start("j1");
        _sides.Clear();
        return Task.FromResult(DriverHost.Ok());
    }

    public async Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        var side = r.Instance!;
        return r.Action switch
        {
            "read" => await ReadAsync(side),
            "save" => await SaveAsync(side),
            _ => DriverHost.Unsupported(r.Action!),
        };
    }

    // How late each side's call starts, in ms (STATEWALK_SLOW_START_MS, default 0). A slow or loaded machine is the
    // same as a late start; the sample's tests set it to show no verdict depends on how fast the machine is.
    private static readonly int SlowStart = int.TryParse(Environment.GetEnvironmentVariable("STATEWALK_SLOW_START_MS"), out var ms) ? ms : 0;

    // The longest a side may take to reach its point or answer. Past it the step is a driver fault, never a verdict.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // Start the side's call and let it run to its pause point. A call that answers before it gets there was refused.
    // Nothing here waits on a clock for its answer: the call has no lock to block on, so it parks or it answers, and
    // a slow machine only makes that later.
    private async Task<Reply> ReadAsync(string side)
    {
        if (_sides.ContainsKey(side)) return DriverHost.Unsupported($"{side} has already read the job");
        _seams.Arm(side, Points[side]);
        var work = _seams.Run(side, async () =>
        {
            if (SlowStart > 0) await Task.Delay(SlowStart);
            return side == "worker"
                ? new Worker(_store).Complete("j1", "42 rows").ToString()
                : new Canceller(_store).Cancel("j1").ToString();
        });
        var parked = _seams.UntilParkedAsync(side, Points[side]);
        if (await Task.WhenAny(parked, work, Task.Delay(Bound)) is var first && first == parked && await parked)
        {
            _sides[side] = work;
            return DriverHost.Done();
        }
        if (work.IsCompleted)
            return DriverHost.Refused(await work == nameof(Cancellation.AlreadyFinished) ? "already_finished" : "cancelled");
        return Reply.Fault($"{side} neither reached {Points[side]} nor answered within {Bound.TotalSeconds:0} s");
    }

    // Let the parked side write, and wait for what it is told.
    private async Task<Reply> SaveAsync(string side)
    {
        if (!_sides.TryGetValue(side, out var work) || work.IsCompleted) return DriverHost.Unsupported($"{side} is not waiting to write");
        _seams.Go(side);
        return await Task.WhenAny(work, Task.Delay(Bound)) == work
            ? DriverHost.Done()
            : Reply.Fault($"{side} did not answer within {Bound.TotalSeconds:0} s of its write");
    }

    public Task<Reply> ObserveAsync(Request r, CancellationToken ct)
    {
        var state = r.Machine switch
        {
            "Job" => _store.Get("j1").State.ToString(),
            _ => Side(r.Instance!),
        };
        return Task.FromResult(DriverHost.Ok(state));
    }

    // A side's state is what its call has done: not started, parked after its read, or the answer it was given.
    private string Side(string side)
    {
        if (!_sides.TryGetValue(side, out var work)) return side == "worker" ? "Working" : "Idle";
        if (!work.IsCompleted) return "Read";
        return work.Result switch
        {
            nameof(Completion.Completed) => "Saved",
            nameof(Cancellation.AlreadyFinished) => "TooLate",
            nameof(Cancellation.Cancelled) when side == "canceller" => "Confirmed",
            _ => "Lost",
        };
    }

    public Task ShutdownAsync()
    {
        _seams.Dispose();
        return Task.CompletedTask;
    }
}
