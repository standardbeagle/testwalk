using System.Diagnostics;
using Statewalk.Driver;
using Testwalk.Scheduling;

// The adapter between kept.kdl and testwalk's KeptResults: run A and run B are two openings of the notes, the tree is a
// word the notes are asked to read again, and the file is read as another process sees it.
return await DriverHost.RunAsync(new KeptDriver());

sealed class KeptDriver : IDriverHandler
{
    private const string Tier = "unit";
    private const string Test = "t";

    private readonly string _directory = Directory.CreateTempSubdirectory("testwalk-kept-model-").FullName;
    private int _round;
    private string _tree = "same";
    private KeptResults? _a;
    private KeptResults? _b;
    private string _runA = "WaitsA";
    private string _runB = "WaitsB";
    private string _test = "NotRun";
    private string _ranOn = "Nothing";

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "kept", Adapters = ["api"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        await CloseAsync();
        _round++;
        (_tree, _runA, _runB, _test, _ranOn) = ("same", "WaitsA", "WaitsB", "NotRun", "Nothing");
        return DriverHost.Ok();
    }

    // The notes are named by the inputs, as RunInputs.Key names them.
    private string PathNow => Path.Combine(_directory, $"{_round}-{_tree}.jsonl");

    private string PathOfA => Path.Combine(_directory, $"{_round}-same.jsonl");

    private KeptResults? Open(string run, bool resume) =>
        KeptResults.Open(PathNow, run, resume, _tree, _ => Task.FromResult<string?>(_tree), settle: TimeSpan.FromHours(1));

    // The order of a run's own calls (it notes nothing before it began or after its end) is this adapter's; who may have
    // the notes, and what they name, is the product's answer below.
    private bool InOrder(string action) => action switch
    {
        "change" => _tree == "same" && (_runA is "RunsA" or "CutA") && _runB == "WaitsB",
        "changeBack" => _tree != "same" && _runB == "WaitsB" && _test != "Waiting",
        "startA" => _runA == "WaitsA",
        "pass" or "passOnOther" => _runA == "RunsA" && _test == "NotRun" && (_tree == "same") == (action == "pass"),
        "settle" or "settleOnOther" => _runA == "RunsA" && _test == "Waiting" && (_tree == "same") == (action == "settle"),
        "refute" => _runA == "RunsA" && (_test is "Waiting" or "Written"),
        "cutA" or "endA" => _runA == "RunsA",
        "takeSome" or "takeEmpty" or "beside" => _runA != "WaitsA" && _runB == "WaitsB",
        "endB" => _runB is "UsesB" or "FreshB",
        _ => true,
    };

    public async Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        if (!InOrder(r.Action!)) return DriverHost.Refused("not-now");
        switch (r.Action)
        {
            case "change": _tree = "changed"; return DriverHost.Done();
            case "changeBack": _tree = "same"; return DriverHost.Done();
            case "startA":
                _a = Open("a", resume: false);
                if (_a is null) return DriverHost.Refused("held");
                _runA = "RunsA";
                return DriverHost.Done();
            case "pass" or "passOnOther":
                await _a!.PassedAsync(Tier, Test, 1, TimeSpan.FromSeconds(1), ct);
                (_test, _ranOn) = ("Waiting", _tree == "same" ? "ItsTree" : "OtherTree");
                return DriverHost.Done();
            case "settle" or "settleOnOther":
                await _a!.SettleAsync(ct);
                _test = _a.Stopped is null ? "Written" : "Dropped";
                return DriverHost.Done();
            case "refute":
                await _a!.NotPassedAsync(Tier, Test);
                _test = "Refuted";
                return DriverHost.Done();
            case "cutA":
                // As the kernel does it: the file is closed as it is, and nothing waiting is written.
                await _a!.DisposeAsync();
                (_a, _runA) = (null, "CutA");
                return DriverHost.Done();
            case "endA":
                await _a!.EndedAsync();
                await _a.DisposeAsync();
                (_a, _runA) = (null, "DoneA");
                return DriverHost.Done();
            case "takeSome" or "takeEmpty" or "beside":
                // Another tree's notes are another file: opened, and naming nothing, they are B's alone.
                var b = Open("b", resume: true);
                var (step, state) = b is null || (_tree != "same" && b.Kept.IsEmpty) ? ("beside", "AloneB")
                    : b.Kept.IsEmpty ? ("takeEmpty", "FreshB") : ("takeSome", "UsesB");
                if (step != r.Action)
                {
                    if (b is not null) await b.DisposeAsync();
                    return DriverHost.Refused($"the notes say {step}");
                }
                (_b, _runB) = (b, state);
                return DriverHost.Done();
            case "endB":
                await _b!.EndedAsync();
                await _b.DisposeAsync();
                (_b, _runB) = (null, "DoneB");
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported(r.Action!);
        }
    }

    public async Task<Reply> ObserveAsync(Request r, CancellationToken ct) => DriverHost.Ok(r.Machine switch
    {
        "Notes" => await NamedAsync(ct) ? "Some" : "Empty",
        "Tree" => _tree == "same" ? "Same" : "Changed",
        "RanOn" => _ranOn,
        "Test" => _test,
        "RunA" => _runA,
        _ => _runB,
    });

    // What the file says of the test, read by a process that asks for no lock: its last line of it, a pass or a strike.
    private async Task<bool> NamedAsync(CancellationToken ct)
    {
        if (!File.Exists(PathOfA)) return false;
        var start = new ProcessStartInfo("cat") { RedirectStandardOutput = true };
        start.ArgumentList.Add(PathOfA);
        using var cat = Process.Start(start)!;
        var text = await cat.StandardOutput.ReadToEndAsync(ct);
        await cat.WaitForExitAsync(ct);
        var last = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return last is not null && !last.Contains("\"struck\":true", StringComparison.Ordinal);
    }

    private async Task CloseAsync()
    {
        if (_a is not null) await _a.DisposeAsync();
        if (_b is not null) await _b.DisposeAsync();
        (_a, _b) = (null, null);
    }

    public async Task ShutdownAsync()
    {
        await CloseAsync();
        Directory.Delete(_directory, recursive: true);
    }
}
