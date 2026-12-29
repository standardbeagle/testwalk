using System.Text.Json.Nodes;
using Statewalk.Driver;
using Testwalk.Engine;
using Testwalk.Tests;

// The adapter between ledger.kdl and testwalk's ledger: a run is a RunLedger and its teardown in this process, a reap is
// LedgerReaper over its directory, and both reach a Keycloak that answers or does not.
return await DriverHost.RunAsync(new LedgerDriver());

sealed class LedgerDriver : IDriverHandler
{
    // Only a silent Keycloak is waited for, and this long; one that answers has the product's own limit.
    private static readonly TimeSpan SilentFor = TimeSpan.FromMilliseconds(100);

    private readonly string _directory = Directory.CreateTempSubdirectory("testwalk-ledger-model-").FullName;
    private readonly FakeKeycloak _keycloak = new();
    private int _round;
    private RunLedger? _ledger;
    private string _run = "Waits";
    private bool _verdict;

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "ledger", Adapters = ["api"] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        _round++;
        (_ledger, _run, _verdict, _keycloak.Silent) = (null, "Waits", false, false);
        return Task.FromResult(DriverHost.Ok());
    }

    private string Ledgers => Path.Combine(_directory, $"{_round}");

    private string LedgerFile => Path.Combine(Ledgers, $"run{_round}.json");

    private string Realm => $"wtt-run{_round}";

    private TimeSpan? Within => _keycloak.Silent ? SilentFor : null;

    // The order of a run's own steps is this adapter's; what becomes of the realm and the ledger is the product's.
    private bool InOrder(string action) => action switch
    {
        "stopAnswering" => !_keycloak.Silent && _run != "Waits",
        "answerAgain" => _keycloak.Silent,
        "start" => _run == "Waits",
        "tearDown" or "tearDownUnanswered" => _run == "Runs" && _keycloak.Silent == (action == "tearDownUnanswered"),
        "reap" or "reapUnanswered" => _run == "Over" && File.Exists(LedgerFile) && _keycloak.Silent == (action == "reapUnanswered"),
        _ => true,
    };

    public async Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        if (!InOrder(r.Action!)) return DriverHost.Refused("not-now");
        switch (r.Action)
        {
            case "stopAnswering": _keycloak.Silent = true; return DriverHost.Done();
            case "answerAgain": _keycloak.Silent = false; return DriverHost.Done();
            case "start":
                _ledger = RunLedger.Open(Ledgers, $"run{_round}", _directory);
                _ledger.Add(new LedgerRealm(Realm, _keycloak.Service.Port));
                _keycloak.AddRealm(Realm);
                _run = "Runs";
                return DriverHost.Done();
            case "tearDown" or "tearDownUnanswered":
                try
                {
                    // As TestRunner does it: the ledger goes only when nothing survived.
                    if ((await LedgerTeardown.TearDownAsync(_ledger!.Record, [_keycloak.Service], Within)).IsEmpty) _ledger.Delete();
                    _verdict = true;
                }
                catch (Exception e)
                {
                    await Console.Error.WriteLineAsync($"the teardown threw {e.GetType().Name}: {e.Message}");
                }
                _run = "Over";
                if (File.Exists(LedgerFile)) RunnerHasEnded();
                return DriverHost.Done();
            case "reap" or "reapUnanswered":
                await LedgerReaper.ReapDeadAsync(Ledgers, [_keycloak.Service], Within);
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported(r.Action!);
        }
    }

    // The ledger names this process as its runner, which goes on: the reap has to see one that is gone.
    private void RunnerHasEnded()
    {
        var record = JsonNode.Parse(File.ReadAllText(LedgerFile))!;
        record["runner"]!["startTime"] = 0;
        File.WriteAllText(LedgerFile, record.ToJsonString());
    }

    public Task<Reply> ObserveAsync(Request r, CancellationToken ct) => Task.FromResult(DriverHost.Ok(r.Machine switch
    {
        "Service" => _keycloak.Silent ? "Silent" : "Answers",
        "Realm" => _run == "Waits" ? "NoRealm" : _keycloak.Realms.Contains(Realm) ? "Made" : "Dropped",
        "Ledger" => _run == "Waits" ? "NoLedger" : File.Exists(LedgerFile) && File.ReadAllText(LedgerFile).Contains(Realm, StringComparison.Ordinal) ? "Names" : "Cleared",
        "Verdict" => _verdict ? "Given" : "Owed",
        _ => _run,
    }));

    public Task ShutdownAsync()
    {
        _keycloak.Dispose();
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }
}
