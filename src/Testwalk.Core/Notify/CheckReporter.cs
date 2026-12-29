using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Notify;

/// <summary>What a check is: its kind (<c>build</c> or <c>test</c>), the name it is listed under, and the command that runs it again.</summary>
public sealed record CheckStart(string Kind, string Tool, string Command);

/// <summary>One thing a check found, at a place in the repository when it has one.</summary>
public sealed record CheckDiagnostic(string Severity, string Message, SourceLocation? Location = null, string? Code = null);

/// <summary>One test that failed, and where.</summary>
public sealed record CheckFailedTest(string Name, string? Message, SourceLocation? Location);

/// <summary>How a check ended: whether it passed, testwalk's exit code for it, its counts, and what it found.</summary>
public sealed record CheckEnd(bool Passed, int ExitCode, int TestsPassed, int TestsFailed, int TestsSkipped,
    ImmutableArray<CheckDiagnostic> Diagnostics, ImmutableArray<CheckFailedTest> FailedTests);

/// <summary>A check begun and not yet ended. Its id is BeagleTerm's, null until it answered.</summary>
public sealed class OpenCheck(CheckStart start)
{
    public CheckStart Start => start;

    internal string? Id { get; set; }
}

/// <summary>
/// Reports the run to the BeagleTerm on this host, if there is one, as checks: its Checks panel then shows each tier
/// running, its counts, its failed tests by name and where they failed, however the run was started (a terminal, an
/// agent, a daemon's step with no terminal at all). It goes through BeagleTerm's own command line
/// (<c>bctl check report</c>), which finds the host's daemon by itself.
///
/// <para>The run never depends on it. Calls are made one after another beside the run, each bounded by
/// <see cref="CallTimeout"/>; a BeagleTerm that does not answer the first is not asked again, and one that did answer is
/// given up at the second failure, so a slow moment costs one call and a dead daemon a bounded wait; and nothing is
/// printed, since a host with the command and no daemon running is an ordinary one. <c>TESTWALK_CHECKS=verbose</c>
/// says on stderr what went wrong, and <c>TESTWALK_CHECKS=off</c> reports nothing.</para>
/// </summary>
public sealed class CheckReporter : IAsyncDisposable
{
    public const string Variable = "TESTWALK_CHECKS";

    /// <summary>The longest one call may take: a local socket's answer takes milliseconds.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    // The failures a BeagleTerm that has answered is given before the run stops asking it.
    private const int MaxFailures = 2;

    // What BeagleTerm keeps of a check is 200 diagnostics, 100 failed tests and 500 characters of a message. One more of
    // each is sent, so it marks the check cut short rather than showing a part as the whole.
    public const int MaxDiagnostics = 201;
    public const int MaxFailedTests = 101;
    private const int MaxMessage = 501;
    private const int MaxName = 300;
    private const string RuntimeDirectory = "XDG_RUNTIME_DIR";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string? _bctl;
    private readonly string? _setsid;
    private readonly string _workingDirectory;
    private readonly TextWriter? _verbose;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly List<OpenCheck> _open = [];
    private Task _calls = Task.CompletedTask;
    private volatile bool _off;
    // Read and written by one call at a time.
    private bool _answered;
    private int _failures;

    private CheckReporter(string? bctl, string? setsid, string workingDirectory, TextWriter? verbose, TimeProvider? time = null)
    {
        (_bctl, _setsid, _workingDirectory, _verbose) = (bctl, setsid, workingDirectory, verbose);
        _time = time ?? TimeProvider.System;
        _off = bctl is null;
    }

    /// <summary>A reporter to nobody.</summary>
    public static CheckReporter None => new(null, null, "", null);

    /// <summary>
    /// The host's reporter: BeagleTerm's command line where BeagleTerm installs it (<c>~/.beagle-term/bctl</c>; a daemon's
    /// PATH does not name that directory), else <c>beaglectl</c> or <c>bctl</c> on PATH. It reports to nobody when there is none, when
    /// <see cref="Variable"/> is <c>off</c>, and inside another run (a test that itself runs testwalk is that run's
    /// test, not a run anybody asked for).
    /// </summary>
    public static CheckReporter For(Func<string, string?> environment, string workingDirectory, TextWriter stderr, TimeProvider? time = null)
    {
        var mode = environment(Variable);
        if (mode == "off" || environment(Engine.RunLedger.RunVariable) is { Length: > 0 }) return None;
        var path = environment("PATH");
        var bctl = (HostTools.Home(environment) is { Length: > 0 } home ? ProgramPath.Resolve(Path.Combine(home, ".beagle-term", "bctl"), workingDirectory, path) : null)
            ?? ProgramPath.Resolve("beaglectl", workingDirectory, path)
            ?? ProgramPath.Resolve("bctl", workingDirectory, path);
        return bctl is null ? None : new(bctl, ProgramPath.Resolve("setsid", workingDirectory, path), Path.GetFullPath(workingDirectory), mode == "verbose" ? stderr : null, time);
    }

    /// <summary>Begins a check, shown as running; <paramref name="opened"/> is told its id once BeagleTerm gave one.</summary>
    public OpenCheck Begin(CheckStart start, Action<string>? opened = null)
    {
        var check = new OpenCheck(start);
        lock (_gate) _open.Add(check);
        Queue(async () =>
        {
            var reply = await CallAsync(Record(check, "running"));
            check.Id = JsonNode.Parse(reply)?["id"]?.GetValue<string>() ?? throw new InvalidOperationException("BeagleTerm's reply names no id");
            opened?.Invoke(check.Id);
        });
        return check;
    }

    /// <summary>Ends <paramref name="check"/> as <paramref name="end"/> says; <paramref name="closed"/> is told its id then.</summary>
    public void End(OpenCheck check, CheckEnd end, Action<string>? closed = null)
    {
        var record = Record(check, end.Passed ? "passed" : "failed");
        record["exitCode"] = end.ExitCode;
        record["passed"] = end.TestsPassed;
        record["failed"] = end.TestsFailed;
        record["skipped"] = end.TestsSkipped;
        record["errors"] = end.Diagnostics.Count(d => d.Severity == "error");
        record["warnings"] = end.Diagnostics.Count(d => d.Severity == "warning");
        // A failed test at a known place is a diagnostic too, which is what lists it by file and line. It is counted
        // once, as a failed test.
        var located = end.FailedTests.Where(t => t.Location is not null)
            .Select(t => new CheckDiagnostic("error", t.Message is null ? $"{t.Name} failed" : $"{t.Name}: {t.Message}", t.Location));
        record["diagnostics"] = new JsonArray([.. end.Diagnostics.Concat(located).Take(MaxDiagnostics).Select(d => Place(d.Location, new JsonObject
        {
            ["severity"] = d.Severity,
            ["code"] = d.Code,
            ["message"] = Clip(d.Message, MaxMessage),
        }))]);
        record["failedTests"] = new JsonArray([.. end.FailedTests.Take(MaxFailedTests).Select(t => Place(t.Location, new JsonObject
        {
            ["name"] = Clip(t.Name, MaxName),
            ["message"] = t.Message is null ? null : Clip(t.Message, MaxMessage),
        }))]);
        Close(check, record, closed);
    }

    /// <summary>Ends the check <paramref name="id"/>, which a run that was killed left open; <paramref name="closed"/> is told once BeagleTerm shows it no longer.</summary>
    public void Abandoned(string id, Action closed) => Queue(async () =>
    {
        await EndKnownAsync(new JsonObject { ["id"] = id, ["state"] = "cancelled" });
        closed();
    });

    /// <summary>Every check still open is ended as cancelled, and every call made has been answered or given up.</summary>
    public async ValueTask DisposeAsync()
    {
        OpenCheck[] left;
        lock (_gate) left = [.. _open];
        foreach (var check in left) Close(check, Record(check, "cancelled"), null);
        await _calls;
    }

    private void Close(OpenCheck check, JsonObject record, Action<string>? closed)
    {
        lock (_gate)
            if (!_open.Remove(check)) return;
        Queue(async () =>
        {
            if (check.Id is not { } id) return;
            record["id"] = id;
            try
            {
                await CallAsync(record);
            }
            catch (BctlRefusedException)
            {
                // A BeagleTerm restarted since the check began knows no such id; the result is still told, as a check of its own.
                record.Remove("id");
                await CallAsync(record);
            }
            catch (TimeoutException) when (!_off)
            {
                // Told again, since a check left open shows as running for good. It may have been kept the first time, and
                // its id is then a finished check's: never told as a check of its own, which would show the result twice.
                await EndKnownAsync(record);
            }
            closed?.Invoke(id);
        });
    }

    /// <summary>
    /// Tells <paramref name="record"/> of a check that may have ended already. BeagleTerm refuses the id then, and its
    /// command line exits the same when no daemon answers it, so a refusal counts only from one that answers.
    /// </summary>
    private async Task EndKnownAsync(JsonObject record)
    {
        try
        {
            await CallAsync(record);
        }
        catch (BctlRefusedException)
        {
            await CallAsync(null, "check", "list");
        }
    }

    private JsonObject Record(OpenCheck check, string state) => new()
    {
        ["kind"] = check.Start.Kind,
        ["tool"] = check.Start.Tool,
        ["state"] = state,
        ["cwd"] = _workingDirectory,
        ["command"] = check.Start.Command,
    };

    private static JsonObject Place(SourceLocation? location, JsonObject item)
    {
        if (location is null) return item;
        item["file"] = location.File;
        if (location.Line is { } line) item["line"] = line;
        if (location.Column is { } column) item["col"] = column;
        return item;
    }

    // Never half of a surrogate pair, which JSON cannot carry.
    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    /// <summary>Makes <paramref name="call"/> after the ones before it, off the caller's thread, unless BeagleTerm has been given up (<see cref="Failed"/>).</summary>
    private void Queue(Func<Task> call)
    {
        lock (_gate)
        {
            if (_off) return;
            _calls = AfterAsync(_calls);
        }

        async Task AfterAsync(Task earlier)
        {
            await earlier.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (_off) return;
            try
            {
                await call().ConfigureAwait(false);
                _answered = true;
            }
            // Whatever went wrong, it is not the run's: the run goes on and its verdict stands.
            catch (Exception e)
            {
                // One that timed out was counted as it did.
                if (e is not TimeoutException) Failed();
                if (_verbose is not null)
                    await _verbose.WriteLineAsync($"testwalk: BeagleTerm was not told{(_off ? ", and is not for the rest of this run" : "")}: {e.Message}").ConfigureAwait(false);
            }
        }
    }

    private void Failed()
    {
        if (++_failures >= MaxFailures || !_answered) _off = true;
    }

    /// <summary>One <c>bctl check report</c> of <paramref name="record"/>: what it printed.</summary>
    private Task<string> CallAsync(JsonObject record) => CallAsync(record, "check", "report", "--format", "beagle-json", "--file", "-");

    /// <summary>One <c>bctl</c> with <paramref name="args"/>, given <paramref name="record"/> on its stdin: what it printed.</summary>
    private async Task<string> CallAsync(JsonObject? record, params string[] args)
    {
        // In a session of its own where the host has setsid: a Ctrl-C at the terminal reaches this process, which then ends its checks.
        var start = new ProcessStartInfo(_setsid ?? _bctl!)
        {
            WorkingDirectory = _workingDirectory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (_setsid is not null) start.ArgumentList.Add(_bctl!);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // BeagleTerm's socket is in the user's runtime directory, which a cron job or a scrubbed environment does not name.
        if (OperatingSystem.IsLinux() && !start.Environment.ContainsKey(RuntimeDirectory) && $"/run/user/{EffectiveUser()}" is var runtime && Directory.Exists(runtime))
            start.Environment[RuntimeDirectory] = runtime;
        using var deadline = new CancellationTokenSource(CallTimeout, _time);
        using var process = OrphanReaper.Start(start) ?? throw new InvalidOperationException($"{_bctl} did not start");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                if (record is not null) await process.StandardInput.WriteAsync(record.ToJsonString(Json).AsMemory(), deadline.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It ended without reading it all; its exit says why.
            }
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(output, error);
            return process.ExitCode == 0 ? await output : throw new BctlRefusedException($"{_bctl} exited {process.ExitCode}: {(await error).Trim()}");
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Failed();
            throw new TimeoutException($"{_bctl} did not answer within {CallTimeout.TotalSeconds:0} s");
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    private sealed class BctlRefusedException(string message) : Exception(message);
}
