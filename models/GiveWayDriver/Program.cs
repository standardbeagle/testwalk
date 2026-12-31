using System.Diagnostics;
using Statewalk.Driver;
using Testwalk.Batching;
using Testwalk.Engine;
using Testwalk.Models;
using Testwalk.Notify;
using Testwalk.Runs;

// The adapter between giveway.kdl and testwalk's ModelsTier: a tier of one model with two commands, `kw conform` and `kw verify`
// (the one that would run a container). Their tool is a script that notes that it began, waits to be let go, and notes that it
// ended; the room is the real room file. Everything observed is read from what those processes left and what the tier answered.
return await DriverHost.RunAsync(new GiveWayDriver());

sealed class GiveWayDriver : IDriverHandler
{
    private const string Plain = "conform", Container = "verify";

    private const string Tool = """
        #!/bin/sh
        echo "begin $3 $$" >> log
        until [ -e "go-$3" ]; do sleep 0.02; done
        echo "end $3 $$" >> log
        """;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly string _root = Directory.CreateTempSubdirectory("testwalk-giveway-model-").FullName;
    private int _round;
    private string _room = "Enough";
    private CancellationTokenSource? _stop;
    private RunLedger? _ledger;
    private Task<ModelsTierRun>? _tier;
    private TextWriter _lines = TextWriter.Null;

    private string Repo => Path.Combine(_root, $"{_round}");

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "giveway", Adapters = ["api"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        await CloseAsync();
        _round++;
        _room = "Enough";
        var reports = Path.Combine(Repo, "reports");
        Directory.CreateDirectory(reports);
        var tool = Path.Combine(Repo, "tool");
        await File.WriteAllTextAsync(tool, Tool.Replace("\r", "", StringComparison.Ordinal), ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllTextAsync(Path.Combine(Repo, "log"), "", ct);
        var plan = TestPlanFile.Read($"tier \"models\" {{\n  kw \"{Plain}\" \"a.kw\"\n  kw \"{Container}\" \"a.kw\"\n}}\n");
        var processes = new LedgeredProcesses(_ledger = RunLedger.Open(Path.Combine(_root, "ledger"), $"round-{_round}", Repo), Repo,
            new CredentialScan(new RunValues([])), reports);
        var written = new StringWriter();
        // Its own lock is the one the synchronized writer takes.
        (_lines, _written) = (TextWriter.Synchronized(written), written.ToString);
        _stop = new CancellationTokenSource();
        // As inside a tman run, so that the tool is not started through another.
        _tier = new ModelsTier(plan.Tiers[0], Notifier.None, _lines, "giveway", roomFile: new RoomFile(Path.Combine(Repo, "room"), TimeSpan.FromMilliseconds(10)))
            .RunAsync(processes, new Dictionary<string, string> { ["TESTWALK_KW"] = tool }, reports, [], name => name == "TMAN_RUN_ID" ? "giveway" : null, _stop.Token, Repo);
        return await UntilAsync(() => Count("begin", Plain) == 1) ? DriverHost.Ok() : Reply.Fault($"the first command never began: {Said()}");
    }

    public async Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        var (plain, container) = (StateOf(Plain), StateOf(Container));
        // Asking is the scheduler's, and it knows no more than its own file; which of the two gives is the model's own word.
        var inOrder = r.Action switch
        {
            "take" => _room == "Enough" && container != "Ended",
            "takeNow" => _room != "GoneNow" && container != "Ended",
            "give" => _room != "Enough" && plain != "Ended",
            "giveForTheNext" => _room != "Enough" && plain == "Ended" && container != "Ended",
            "end" => plain == "Runs" && _room == "Enough",
            "endWithoutRoom" => plain == "Runs" && _room != "Enough",
            "endContainer" => container == "Runs",
            _ => true,
        };
        if (!inOrder) return DriverHost.Refused("not-now");
        switch (r.Action)
        {
            case "take":
                return await SayAsync("Gone", """{"cores": 0}""");
            case "takeNow":
                var asked = await SayAsync("GoneNow", """{"cores": 0, "now": true}""");
                if (plain == "Runs") await UntilAsync(() => StateOf(Plain) != "Runs");
                // Nothing may happen to a command that runs a container: a moment for it to happen all the same.
                else if (container == "Runs") await Task.Delay(100, ct);
                return asked;
            case "give" or "giveForTheNext":
                var given = await SayAsync("Enough", """{"cores": 1}""");
                if (plain == "Stopped") await UntilAsync(() => StateOf(Plain) == "Runs");
                if (plain == "Ended") await UntilAsync(() => StateOf(Container) == "Runs");
                return given;
            case "end" or "endWithoutRoom":
                var yields = Yields();
                Go(Plain);
                // Asked once, a model gives way before its next command though the room has come back since, and is taken up again at
                // once: with room, that it gave way is not yet the end of the step.
                await UntilAsync(() => StateOf(Plain) == "Ended" && (StateOf(Container) == "Runs" || (_room != "Enough" && Yields() > yields)));
                return DriverHost.Done();
            case "endContainer":
                Go(Container);
                await Task.WhenAny(_tier!, Task.Delay(Patience, ct));
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported(r.Action!);
        }
    }

    public Task<Reply> ObserveAsync(Request r, CancellationToken ct) => Task.FromResult(_tier is { IsFaulted: true } broken
        ? Reply.Fault($"the tier threw: {broken.Exception!.GetBaseException().Message}")
        : DriverHost.Ok(r.Machine switch
        {
            "Room" => _room,
            "Plain" => StateOf(Plain),
            "OwnEnd" => Count("end", Plain) > 0 ? "Yes" : "No",
            "Container" => StateOf(Container),
            // The script's stands for docker's: it is up from the command's begin to the command's own end.
            "Box" => Count("begin", Container) > Count("end", Container) ? "Up" : "Down",
            _ => ReportNow(),
        }));

    private string ReportNow()
    {
        if (_tier is not { IsCompletedSuccessfully: true } tier) return "None";
        var seen = tier.Result.Seen;
        return tier.Result.Output.ExitCode == 0 && seen.Length == 2 && seen.All(s => s.Outcome == 'P')
            && Count("end", Plain) == 1 && Count("end", Container) == 1 && Count("begin", Container) == 1 ? "Whole" : $"Broken ({string.Join(", ", seen)})";
    }

    // Of the command's last process: its end if it noted one, else whether it still lives.
    private string StateOf(string command)
    {
        if (Log().LastOrDefault(l => l[1] == command) is not { } last) return command == Plain ? "Unstarted" : "Waits";
        if (last[0] == "end") return "Ended";
        return RunProcesses.Host.Find(int.Parse(last[2])) is { } process && RunProcesses.Host.Lives(process) ? "Runs" : "Stopped";
    }

    private int Count(string word, string command) => Log().Count(l => l[0] == word && l[1] == command);

    // Whole lines only: a process may be writing one.
    private string[][] Log()
    {
        var text = File.ReadAllText(Path.Combine(Repo, "log"));
        return [.. text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' '))];
    }

    private void Go(string command) => File.WriteAllText(Path.Combine(Repo, $"go-{command}"), "");

    private async Task<Reply> SayAsync(string state, string room)
    {
        var heard = Heard();
        var path = Path.Combine(Repo, "room");
        await File.WriteAllTextAsync(path + ".new", room);
        File.Move(path + ".new", path, overwrite: true);
        if (!await UntilAsync(() => Heard() > heard)) return Reply.Fault($"the tier never heard of its room: {Said()}");
        _room = state;
        return DriverHost.Done();
    }

    private int Heard() => Said().Split("  ROOM ").Length;

    private int Yields() => Said().Split("  YIELD ").Length;

    private string Said()
    {
        lock (_lines) return _written();
    }

    private Func<string> _written = () => "";

    private static async Task<bool> UntilAsync(Func<bool> what)
    {
        for (var since = Stopwatch.StartNew(); since.Elapsed < Patience; await Task.Delay(5))
            if (what()) return true;
        return what();
    }

    private async Task CloseAsync()
    {
        if (_stop is null) return;
        await _stop.CancelAsync();
        try { await _tier!; }
        catch (Exception) { }
        _stop.Dispose();
        // The tier's batches had their temporary directories beside the round's own.
        await LedgerTeardown.TearDownAsync(_ledger!.Record, []);
        (_stop, _tier) = (null, null);
    }

    public async Task ShutdownAsync()
    {
        await CloseAsync();
        Directory.Delete(_root, recursive: true);
    }
}
