using System.Diagnostics;
using Statewalk.Driver;
using Testwalk.Engine;
using Testwalk.Runs;
using Testwalk.ServiceLeases;

// The adapter between service-lease.kdl and testwalk's ServiceLease. A run is a process of this program that takes a lease as
// `testwalk` does and then waits to be killed, so that its end is a real one; the watchers are the product's own, and their grace
// period is over when their `sleep` is ended. What is observed is read from the processes and from the script that stands in for docker.
if (args is ["hold", var docker, var leases])
{
    using var lease = new ServiceLease(new DockerCli(docker), leases, [FakeDocker.Container]);
    await lease.StartAsync(FakeDocker.Container, CancellationToken.None);
    Console.WriteLine("held");
    await Task.Delay(Timeout.Infinite);
}
return await DriverHost.RunAsync(new ServiceLeaseDriver());

sealed class ServiceLeaseDriver : IDriverHandler
{
    private sealed record Run(Process Process, ProcStat Watcher)
    {
        public bool WatcherKilled { get; set; }
    }

    private readonly Dictionary<string, Run> _runs = [];
    private FakeDocker _docker = new();
    private bool _byHand;

    private string Leases => Path.Combine(_docker.Bin, "leases");

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "service-lease", Adapters = ["api"] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        Close();
        _docker = new FakeDocker();
        _byHand = false;
        return Task.FromResult(DriverHost.Ok());
    }

    public async Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        var id = r.Instance!;
        var state = r.Machine == "Run" ? StateOf(id) : "";
        // Who may ask when is the model's own word: the product has no say in when a run begins or a process is killed.
        var inOrder = r.Action switch
        {
            "up" => !(_docker.Running && _byHand),
            "stopIdle" => _docker.Running && !_runs.Keys.Any(k => StateOf(k) is "Uses" or "Unwatched"),
            "start" => state == "Waits" && !_docker.Running,
            "join" => state == "Waits" && _docker.Running,
            "end" => state is "Uses" or "Unwatched",
            "killWatcher" => state is "Uses" or "InGrace",
            "graceOverLast" => state == "InGrace" && Last(),
            "graceOverOther" => state == "InGrace" && !Last(),
            _ => true,
        };
        if (!inOrder) return DriverHost.Refused("not-now");
        switch (r.Action)
        {
            case "up":
                // Of a stopped one the harder case: a plain `docker start`, of which no lease hears.
                if (_docker.Running) await ServiceLease.KeepAsync(_docker.Cli, Leases, FakeDocker.Container, ct);
                else await _docker.Cli.RunAsync(["start", FakeDocker.Container], null, ct);
                _byHand = true;
                return DriverHost.Done();
            case "stopIdle":
                await _docker.Cli.RunAsync(["stop", FakeDocker.Container], null, ct);
                return DriverHost.Done();
            case "start" or "join":
                if (r.Action == "start") _byHand = false;
                _runs[id] = await HoldAsync(ct);
                return DriverHost.Done();
            case "end":
                _runs[id].Process.Kill();
                await _runs[id].Process.WaitForExitAsync(ct);
                if (!_runs[id].WatcherKilled) await LeaseWatchers.UntilInGraceAsync(_runs[id].Watcher);
                return DriverHost.Done();
            case "killWatcher":
                LeaseWatchers.Kill(_runs[id].Watcher);
                _runs[id].WatcherKilled = true;
                await LeaseWatchers.UntilGoneAsync(_runs[id].Watcher);
                return DriverHost.Done();
            case "graceOverLast" or "graceOverOther":
                await LeaseWatchers.EndGraceAsync(_runs[id].Watcher);
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported(r.Action!);
        }
    }

    public Task<Reply> ObserveAsync(Request r, CancellationToken ct) => Task.FromResult(DriverHost.Ok(
        r.Machine == "Run" ? StateOf(r.Instance!) : !_docker.Running ? "Stopped" : _byHand ? "ByHand" : "ByRun"));

    private bool Last() => _docker.Running && !_byHand && _runs.Keys.Count(k => StateOf(k) is "Uses" or "Unwatched" or "InGrace") == 1;

    private string StateOf(string id)
    {
        if (!_runs.TryGetValue(id, out var run)) return "Waits";
        return (run.Process.HasExited, LeaseWatchers.Lives(run.Watcher)) switch
        {
            (false, true) => "Uses",
            (false, false) => "Unwatched",
            (true, true) => "InGrace",
            _ => run.WatcherKilled ? "Killed" : "Gone",
        };
    }

    private async Task<Run> HoldAsync(CancellationToken ct)
    {
        var before = _docker.Watchers().Select(w => w.Pid).ToHashSet();
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true };
        foreach (var arg in (string[])[typeof(ServiceLeaseDriver).Assembly.Location, "hold", _docker.Cli.Program, Leases]) start.ArgumentList.Add(arg);
        var process = Process.Start(start)!;
        if (await process.StandardOutput.ReadLineAsync(ct) != "held") throw new InvalidOperationException("the run took no lease");
        return new Run(process, _docker.Watchers().Single(w => !before.Contains(w.Pid)));
    }

    private void Close()
    {
        foreach (var run in _runs.Values.Where(r => !r.Process.HasExited)) run.Process.Kill();
        _runs.Clear();
        _docker.Dispose();
    }

    public Task ShutdownAsync()
    {
        Close();
        return Task.CompletedTask;
    }
}
