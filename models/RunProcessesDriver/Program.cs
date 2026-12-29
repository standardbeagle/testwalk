using System.Diagnostics;
using System.Globalization;
using Statewalk.Driver;
using Testwalk.Engine;
using Testwalk.Runs;

// The adapter between run-processes.kdl and testwalk: the runner is this program started again, so that it can be killed as a
// runner is; it starts, ends and tears down through RunProcesses.Host and the ledger, and this process reaps after it.
return args is ["runner", var directory] ? await Runner.RunAsync(directory) : await DriverHost.RunAsync(new RunProcessesDriver());

static class Runner
{
    public const string Run = "modelled";

    // Leaves an orphan and ends when it is told to, by a file each. perl forks and leaves the session: macOS has no setsid(1).
    private const string Step = """
        echo $$ > step.tmp; mv step.tmp step
        while [ ! -e end ]; do
          if [ -e leave ]; then
            rm leave
            perl -MPOSIX -e 'fork and exit; POSIX::setsid(); exec @ARGV' sh -c 'echo $$ > orphan.tmp; mv orphan.tmp orphan; exec sleep 1000' </dev/null >/dev/null 2>&1
          fi
          sleep 0.01
        done
        """;

    /// <summary>One order a line on stdin, one answer a line on stdout.</summary>
    public static async Task<int> RunAsync(string directory)
    {
        var host = RunProcesses.Host;
        using var adopted = host.Adopt();
        var ledger = RunLedger.Open(Path.Combine(directory, "ledgers"), Run, directory);
        Process? step = null;
        LedgerProcess? recorded = null;
        Console.WriteLine("ready");
        while (await Console.In.ReadLineAsync() is { } order)
        {
            switch (order)
            {
                case "hold":
                    var start = new ProcessStartInfo("/bin/sh", ["-c", Step]) { WorkingDirectory = directory, RedirectStandardInput = true };
                    start.Environment[RunLedger.RunVariable] = Run;
                    host.Hold(start);
                    step = ProgramPath.Start(start);
                    Console.WriteLine(step.Id);
                    break;
                case "release":
                    recorded = host.Started(step!) ?? throw new InvalidOperationException("the step ended before it was let go");
                    ledger.Add(recorded);
                    host.Release(step!, recorded);
                    Console.WriteLine("released");
                    break;
                case "end":
                    await File.WriteAllTextAsync(Path.Combine(directory, "end"), "");
                    await step!.WaitForExitAsync();
                    host.KillGroup(recorded!, ownRun: true);
                    Console.WriteLine("ended");
                    break;
                case "tearDown":
                    var left = await LedgerTeardown.TearDownAsync(ledger.Record, []);
                    if (left.IsEmpty) ledger.Delete();
                    Console.WriteLine($"left {left.Length}");
                    return 0;
            }
        }
        return 0;
    }
}

sealed class RunProcessesDriver : IDriverHandler
{
    private readonly string _root = Directory.CreateTempSubdirectory("testwalk-run-processes-model-").FullName;
    private int _round;
    private Process? _runner;
    private string _state = "Waits";
    private int _held;

    private string Round => Path.Combine(_root, $"{_round}");

    private string Ledger => Path.Combine(Round, "ledgers", $"{Runner.Run}.json");

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "run-processes", Adapters = ["api"] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        Close();
        _round++;
        (_state, _held) = ("Waits", 0);
        Directory.CreateDirectory(Round);
        return Task.FromResult(DriverHost.Ok());
    }

    // The order of a run's own steps is this adapter's; what becomes of the processes and the ledger is the product's.
    private bool InOrder(string action) => action switch
    {
        "begin" => _state == "Waits",
        "hold" => _state == "Runs" && _held == 0,
        "release" => _state == "Runs" && StepState() == "Held",
        "end" => _state == "Runs" && StepState() == "Runs",
        "leave" => StepState() == "Runs" && OrphanState() == "NoOrphan",
        "tearDown" => _state == "Runs" && StepState() != "Held",
        "kill" => _state == "Runs",
        "reap" => _state == "Killed" && File.Exists(Ledger),
        "reapTooEarly" => _state == "Runs" && LedgerState() == "Names",
        _ => true,
    };

    public async Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        if (!InOrder(r.Action!)) return DriverHost.Refused("not-now");
        switch (r.Action)
        {
            case "begin":
                var start = new ProcessStartInfo("dotnet", [typeof(Runner).Assembly.Location, "runner", Round])
                    { RedirectStandardInput = true, RedirectStandardOutput = true };
                _runner = Process.Start(start)!;
                await _runner.StandardOutput.ReadLineAsync(ct);
                _state = "Runs";
                return DriverHost.Done();
            case "hold":
                _held = int.Parse(await TellAsync("hold", ct), CultureInfo.InvariantCulture);
                return DriverHost.Done();
            case "release":
                await TellAsync("release", ct);
                await UntilAsync(() => Pid("step") is not null);
                return DriverHost.Done();
            case "end":
                await TellAsync("end", ct);
                return DriverHost.Done();
            case "leave":
                await File.WriteAllTextAsync(Path.Combine(Round, "leave"), "", ct);
                await UntilAsync(() => Pid("orphan") is not null);
                return DriverHost.Done();
            case "tearDown":
                await TellAsync("tearDown", ct);
                await _runner!.WaitForExitAsync(ct);
                _state = "Over";
                await GoneAsync();
                return DriverHost.Done();
            case "kill":
                var held = StepState() == "Held";
                _runner!.Kill();
                await _runner.WaitForExitAsync(ct);
                _state = "Killed";
                if (held) await GoneAsync();
                return DriverHost.Done();
            case "reap":
                await LedgerReaper.ReapDeadAsync(Path.GetDirectoryName(Ledger)!, []);
                await GoneAsync();
                return DriverHost.Done();
            case "reapTooEarly":
                await LedgerReaper.ReapDeadAsync(Path.GetDirectoryName(Ledger)!, []);
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported(r.Action!);
        }
    }

    private async Task<string> TellAsync(string order, CancellationToken ct)
    {
        await _runner!.StandardInput.WriteLineAsync(order.AsMemory(), ct);
        return await _runner.StandardOutput.ReadLineAsync(ct) ?? throw new InvalidOperationException($"the runner ended at '{order}'");
    }

    private int? Pid(string who) => File.Exists(Path.Combine(Round, who)) ? int.Parse(File.ReadAllText(Path.Combine(Round, who)), CultureInfo.InvariantCulture) : null;

    private static bool Lives(int pid) => RunProcesses.Host.Find(pid) is { } found && RunProcesses.Host.Lives(found);

    // A killed process is gone a moment after its kill; one still there after two seconds is observed as running.
    private Task GoneAsync() => UntilAsync(() => (_held == 0 || !Lives(_held)) && (Pid("orphan") is not { } orphan || !Lives(orphan)));

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var since = Stopwatch.StartNew(); !done() && since.Elapsed < TimeSpan.FromSeconds(2);) await Task.Delay(5);
    }

    private string StepState() => _held == 0 ? "NotStarted" : !Lives(_held) ? "Ended" : Pid("step") is null ? "Held" : "Runs";

    private string OrphanState() => Pid("orphan") is not { } pid ? "NoOrphan" : Lives(pid) ? "Runs" : "Ended";

    private string LedgerState() => _state == "Waits" ? "NoLedger" : !File.Exists(Ledger) ? "Cleared"
        : _held != 0 && File.ReadAllText(Ledger).Contains($"\"pid\": {_held}", StringComparison.Ordinal) ? "Names" : "Open";

    public Task<Reply> ObserveAsync(Request r, CancellationToken ct) => Task.FromResult(DriverHost.Ok(r.Machine switch
    {
        "Step" => StepState(),
        "Orphan" => OrphanState(),
        "Ledger" => LedgerState(),
        _ => _state,
    }));

    private void Close()
    {
        foreach (var pid in new[] { _held, Pid("orphan") ?? 0 }.Where(p => p != 0 && Lives(p))) Process.GetProcessById(pid).Kill();
        if (_runner is { HasExited: false }) _runner.Kill();
        _runner?.Dispose();
        _runner = null;
    }

    public Task ShutdownAsync()
    {
        Close();
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }
}
