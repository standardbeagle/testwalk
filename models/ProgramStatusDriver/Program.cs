using System.Text;
using Statewalk.Driver;
using Testwalk.Notify;

// The adapter between program-status.kdl and testwalk's ProgramStatus: the terminal is a stream, and the model's ticks are the timer's.
return await DriverHost.RunAsync(new ProgramStatusDriver());

sealed class ProgramStatusDriver : IDriverHandler
{
    /// <summary>A terminal that still shows what was written once the program has closed it.</summary>
    private sealed class Screen : MemoryStream
    {
        protected override void Dispose(bool disposing) { }
    }

    private Screen _screen = new();
    private ProgramStatus? _status;
    private bool _over;

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "program-status", Adapters = ["api"] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        (_screen, _over) = (new Screen(), false);
        _status = new ProgramStatus(_screen, "starting", timed: false);
        return Task.FromResult(DriverHost.Ok());
    }

    public Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        switch (r.Action)
        {
            case "tick":
                _status!.Working($"at {_screen.Length}");
                _status.Tick();
                return Task.FromResult(DriverHost.Done());
            case "finish":
                // The model's one refusal: a run ends once.
                if (_over) return Task.FromResult(DriverHost.Refused("over"));
                _over = true;
                _status!.Done("result");
                return Task.FromResult(DriverHost.Done());
            default:
                return Task.FromResult(DriverHost.Unsupported(r.Action!));
        }
    }

    public Task<Reply> ObserveAsync(Request r, CancellationToken ct)
    {
        var shown = Encoding.ASCII.GetString(_screen.ToArray());
        var working = shown.LastIndexOf("state=working", StringComparison.Ordinal);
        var done = shown.LastIndexOf("state=done", StringComparison.Ordinal);
        return Task.FromResult(DriverHost.Ok((_over, shown.Length > 0) switch
        {
            (true, false) => "Silent",
            (true, true) => done > working ? "Result" : "BackToWork",
            (false, true) => "Working",
            _ => "Quiet",
        }));
    }

    public Task ShutdownAsync() => Task.CompletedTask;
}
