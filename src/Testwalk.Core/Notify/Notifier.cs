using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Testwalk.Runs;

namespace Testwalk.Notify;

/// <summary>
/// One thing a run tells as it happens: a test <c>fail</c>ed, or was a <c>flake</c> (failed, then passed alone).
/// <see cref="Repro"/> is the command that runs the test alone; <see cref="ReproArgv"/> the same as an argv.
/// </summary>
public sealed record TestEvent(
    string Event, string Run, string Tier, string Test, string? Name, string? File, double? Seconds, string? Message,
    string Repro, ImmutableArray<string> ReproArgv)
{
    public string Schema => "testwalk.event/1";

    /// <summary>What the test printed with its failure, the end of it past <see cref="MaxOutput"/> characters.</summary>
    public string? Output { get; init; }

    public const int MaxOutput = 4000;

    public static string? Clip(string? output) => output is null ? null : output.Length <= MaxOutput ? output : "…" + output[^MaxOutput..];
}

/// <summary>Where an event goes; a sink that fails is named once on stderr and never fails the run.</summary>
public interface IEventSink
{
    Task SendAsync(TestEvent e, CancellationToken ct);
}

/// <summary>
/// Reports each failure the moment it is known, to every sink: one JSON line on stdout for agents (before the
/// run's result line, which stays the last line), one human line on stderr, and the optional hooks
/// (BeagleTerm, a command). A sink's own failure is reported once on stderr and the run goes on.
/// </summary>
public sealed class Notifier(ImmutableArray<IEventSink> sinks, TextWriter stderr)
{
    private readonly HashSet<IEventSink> _broken = [];
    private readonly SemaphoreSlim _one = new(1, 1);

    public static Notifier None { get; } = new([], TextWriter.Null);

    public ImmutableArray<IEventSink> Sinks => sinks;

    /// <summary>The same notifier with <paramref name="first"/> told before every other sink.</summary>
    public Notifier With(IEventSink first) => new([first, .. sinks], stderr);

    public async Task PublishAsync(TestEvent e, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            foreach (var sink in sinks)
            {
                if (_broken.Contains(sink)) continue;
                try
                {
                    await sink.SendAsync(e, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _broken.Add(sink);
                    await stderr.WriteLineAsync($"testwalk: the {sink.GetType().Name} notification failed and is off for this run: {ex.Message}");
                }
            }
        }
        finally
        {
            _one.Release();
        }
    }
}

/// <summary>
/// When a run's failures were told, in seconds since <paramref name="started"/>, a timestamp of <paramref name="time"/>. A test counts from
/// the first time it was told, and not at all once it is told as a flake; a red verdict that no test explains counts from its own telling.
/// </summary>
public sealed class FailureTimes(TimeProvider time, long started) : IEventSink
{
    // A verdict has no test, and the run's own no tier either.
    private readonly Dictionary<(string? Tier, string? Test), double> _told = [];
    private readonly Lock _gate = new();

    public Task SendAsync(TestEvent e, CancellationToken ct)
    {
        lock (_gate)
        {
            if (e.Event == "flake") _told.Remove((e.Tier, e.Test));
            else _told.TryAdd((e.Tier, e.Test), Now());
        }
        return Task.CompletedTask;
    }

    /// <summary>The red verdict of <paramref name="tier"/>, or of the run (null), is told now; it counts when no failure of it was told before.</summary>
    public void Red(string? tier)
    {
        lock (_gate)
            if (!_told.Keys.Any(k => tier is null || k.Tier == tier)) _told.Add((tier, null), Now());
    }

    /// <summary>The first and the last failure told of <paramref name="tier"/>, or of the whole run (null); nulls when there was none.</summary>
    public (double? First, double? Last) Of(string? tier)
    {
        lock (_gate)
        {
            double[] at = [.. _told.Where(t => tier is null || t.Key.Tier == tier).Select(t => t.Value)];
            return at.Length == 0 ? (null, null) : (at.Min(), at.Max());
        }
    }

    private double Now() => Math.Round(time.GetElapsedTime(started).TotalSeconds, 3);
}

/// <summary>A JSON line per event on stdout: <c>{"schema":"testwalk.event/1","event":"fail",...}</c>.</summary>
public sealed partial class JsonLineSink(TextWriter stdout) : IEventSink
{
    private static readonly EventJson Json = new(new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    [JsonSerializable(typeof(TestEvent))]
    private sealed partial class EventJson : JsonSerializerContext;

    public static string Render(TestEvent e) => JsonSerializer.Serialize(e, Json.TestEvent);

    public async Task SendAsync(TestEvent e, CancellationToken ct)
    {
        await stdout.WriteLineAsync(Render(e));
        await stdout.FlushAsync(ct);
    }
}

/// <summary>A human line per event on stderr: <c>FAIL unit Ns.Test (0.12 s): message — repro: testwalk --tier unit --select Ns.Test</c>.</summary>
public sealed class HumanLineSink(TextWriter stderr) : IEventSink
{
    public static string Render(TestEvent e)
    {
        var word = e.Event == "flake" ? "FLAKE" : "FAIL";
        var seconds = e.Seconds is { } s ? $" ({s.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} s)" : "";
        var message = e.Message is { Length: > 0 } m ? ": " + FirstLine(m) : "";
        return $"{word} {e.Tier} {e.Name ?? e.Test}{seconds}{message} — repro: {e.Repro}";
    }

    public async Task SendAsync(TestEvent e, CancellationToken ct)
    {
        await stderr.WriteLineAsync(Render(e));
        await stderr.FlushAsync(ct);
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length <= 200 ? line : line[..200] + "…";
    }
}

/// <summary>
/// Posts each event to BeagleTerm's notice queue (<c>beaglectl notice post</c>), and, when a target is named,
/// sends it to that process's mailbox (<c>beaglectl msg send</c>). Only built when <c>beaglectl</c> is on PATH.
/// </summary>
public sealed class BeagleTermSink(string beaglectl, string? messageTo, string workingDirectory) : IEventSink
{
    /// <summary>The sink when <c>beaglectl</c> is on <paramref name="path"/>, else null.</summary>
    public static BeagleTermSink? Find(string? path, string? messageTo, string workingDirectory) =>
        ProgramPath.Resolve("beaglectl", workingDirectory, path) is { } found ? new BeagleTermSink(found, messageTo, workingDirectory) : null;

    public async Task SendAsync(TestEvent e, CancellationToken ct)
    {
        var title = $"{(e.Event == "flake" ? "Flaky" : "Failed")}: {e.Name ?? e.Test} ({e.Tier})";
        var body = $"`{e.Test}` in tier `{e.Tier}`{(e.File is { } f ? $" ({f})" : "")}\n\n{e.Message}\n\nReproduce:\n\n```\n{e.Repro}\n```";
        await RunAsync(["notice", "post", "--kind", "update", "--severity", e.Event == "flake" ? "warning" : "error",
            "--category", $"testwalk.{e.Event}", "--key", $"testwalk-{e.Run}-{e.Tier}-{e.Test}", "--title", Clip(title, 120),
            "--summary", Clip(HumanLineSink.Render(e), 200), "--body", body], ct);
        if (messageTo is { Length: > 0 } to) await RunAsync(["msg", "send", to, HumanLineSink.Render(e)], ct);
    }

    private async Task RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(beaglectl) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = OrphanReaper.Start(start) ?? throw new InvalidOperationException("beaglectl did not start");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await Task.WhenAll(output, error);
        if (process.ExitCode != 0) throw new InvalidOperationException($"beaglectl {args[0]} exited {process.ExitCode}: {(await error).Trim()}");
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

/// <summary>
/// Runs a command per event (<c>/bin/sh -c</c>, on Windows <c>cmd.exe /c</c>), the event's JSON on its stdin and in <c>TESTWALK_EVENT</c>, with
/// <c>TESTWALK_EVENT_KIND</c>, <c>TESTWALK_TEST</c>, <c>TESTWALK_TIER</c> and <c>TESTWALK_REPRO</c> beside it.
/// </summary>
public sealed class CommandSink(string command, string workingDirectory) : IEventSink
{
    public async Task SendAsync(TestEvent e, CancellationToken ct)
    {
        var json = JsonLineSink.Render(e);
        // cmd.exe takes the rest of its command line as it stands, less the outer quotes.
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", $"/d /s /c \"{command}\"") : new ProcessStartInfo("/bin/sh", ["-c", command]);
        (start.WorkingDirectory, start.RedirectStandardInput, start.RedirectStandardOutput, start.RedirectStandardError) = (workingDirectory, true, true, true);
        start.Environment["TESTWALK_EVENT"] = json;
        start.Environment["TESTWALK_EVENT_KIND"] = e.Event;
        start.Environment["TESTWALK_TEST"] = e.Test;
        start.Environment["TESTWALK_TIER"] = e.Tier;
        start.Environment["TESTWALK_REPRO"] = e.Repro;
        using var process = OrphanReaper.Start(start) ?? throw new InvalidOperationException("the notify command did not start");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.StandardInput.WriteLineAsync(json.AsMemory(), ct);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It did not read its stdin; the variables carry the same.
        }
        await process.WaitForExitAsync(ct);
        await Task.WhenAll(output, error);
        if (process.ExitCode != 0) throw new InvalidOperationException($"the notify command exited {process.ExitCode}: {(await error).Trim()}");
    }
}
