using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Testwalk.Scheduling;

/// <summary>
/// A test proved by a run that was cut short: its tier and id, its seconds, how long that run's tier had taken by then
/// (<paramref name="Wall"/>, what the tier's time budget must still count), the run, when, and the inputs its driver named for
/// the test then (<see cref="Drivers.DriverTest.Inputs"/>).
/// </summary>
public sealed record KeptResult(string Tier, string Test, double? Seconds, double Wall, string Run, DateTimeOffset At, string? Inputs = null)
{
    /// <summary>The run had less room than it could use, so <see cref="Wall"/> is no measure of the change.</summary>
    public bool Squeezed { get; init; }
}

/// <summary>
/// Every test that passes, noted on disk while the run goes on, so that a run which is stopped, killed or loses its
/// host is gone on from (<c>--resume</c>) and repeats nothing it had proved. The rules:
/// <list type="bullet">
/// <item>Only a pass is noted, after its test ended; a later result of the same test that is no pass strikes it out.</item>
/// <item>The file is named by the run's inputs (<see cref="RunInputs"/>), so another tree, tool or selection has other notes.
/// A note is written only once the tree was read again, after the test, and was still the one the run began with.</item>
/// <item>A test whose driver names its inputs is gone on from only while they are the same; that comes on top of the key.</item>
/// <item>One run has the notes at a time, by a lock that ends with its process; another runs everything.</item>
/// <item>A run that came to its end, green or red, clears them: a suite run twice runs twice.</item>
/// </list>
/// A line cut off by a crash ends the notes there. Model: models/kept.kdl.
/// </summary>
public sealed partial class KeptResults : IAsyncDisposable
{
    /// <summary>Notes older than this are not gone on from: what no key names (a service, a cache) has had time to change.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>How long a pass may wait for its line while its piece runs; at the piece's end its tier settles.</summary>
    public static readonly TimeSpan DefaultSettle = TimeSpan.FromSeconds(5);

    private readonly FileStream _file;
    private readonly Func<CancellationToken, Task<string?>> _tree;
    private readonly string _treeAtStart;
    private readonly string _run;
    private readonly TimeProvider _time;
    private readonly TimeSpan _settle;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<(string Tier, string Test), KeptResult> _pending = [];
    private readonly HashSet<(string Tier, string Test)> _written = [];
    private readonly HashSet<(string Tier, string Test)> _refuted = [];
    private readonly HashSet<string> _forgotten = [];
    private readonly ImmutableArray<KeptResult> _kept;
    private DateTimeOffset _settled;
    private bool _closed;

    private KeptResults(FileStream file, ImmutableArray<KeptResult> kept, string run, string treeAtStart,
        Func<CancellationToken, Task<string?>> tree, TimeProvider time, TimeSpan settle)
    {
        (_file, _kept, _run, _treeAtStart, _tree, _time, _settle) = (file, kept, run, treeAtStart, tree, time, settle);
        foreach (var k in kept) _written.Add((k.Tier, k.Test));
        _settled = time.GetUtcNow();
    }

    /// <summary>The directory notes are kept in, under <paramref name="home"/>.</summary>
    public static string DirectoryUnder(string home) => Path.Combine(home, ".local", "state", "testwalk", "kept");

    /// <summary>What the run may go on from: nothing unless it was opened to resume.</summary>
    public ImmutableArray<KeptResult> Kept => _kept;

    /// <summary>Why nothing more is noted (the tree changed while the run went on, the disk is full), or null.</summary>
    public string? Stopped { get; private set; }

    /// <summary>
    /// The notes at <paramref name="path"/>, held for this run; null when another run holds them. Without
    /// <paramref name="resume"/>, or when they are older than <see cref="MaxAge"/>, they are cleared.
    /// </summary>
    public static KeptResults? Open(string path, string run, bool resume, string treeAtStart, Func<CancellationToken, Task<string?>> tree,
        TimeProvider? time = null, TimeSpan? settle = null)
    {
        time ??= TimeProvider.System;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FileStream file;
        try
        {
            // FileShare.None is an flock the kernel gives back when the process ends, however it ends.
            file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
        try
        {
            var (kept, end) = Read(file);
            var now = time.GetUtcNow();
            if (!resume || kept.Any(k => now - k.At > MaxAge || k.At > now)) (kept, end) = ([], 0);
            file.SetLength(end);
            file.Seek(end, SeekOrigin.Begin);
            return new KeptResults(file, kept, run, treeAtStart, tree, time, settle ?? DefaultSettle);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Notes that <paramref name="test"/> passed; written with the next settling, which this starts when one is due.</summary>
    public async Task PassedAsync(string tier, string test, double? seconds, TimeSpan wall, CancellationToken ct, bool squeezed = false, string? inputs = null)
    {
        bool due;
        lock (_gate)
        {
            if (Stopped is not null || _closed || _refuted.Contains((tier, test)) || _forgotten.Contains(tier)) return;
            _pending[(tier, test)] = new KeptResult(tier, test, seconds, wall.TotalSeconds, _run, _time.GetUtcNow(), inputs) { Squeezed = squeezed };
            due = _time.GetUtcNow() - _settled >= _settle;
        }
        if (due) await SettleAsync(ct);
    }

    /// <summary><paramref name="test"/> ended otherwise after all (a tool may report one test twice): its pass is no proof.</summary>
    public async Task NotPassedAsync(string tier, string test)
    {
        await _one.WaitAsync(CancellationToken.None);
        try
        {
            bool written;
            lock (_gate)
            {
                _refuted.Add((tier, test));
                _pending.Remove((tier, test));
                written = _written.Remove((tier, test)) && !_closed;
            }
            if (written) Append([new Line { Struck = true, Tier = tier, Test = test }]);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary><paramref name="tier"/> is measured again: nothing its first measure proved stands, and nothing more of it is noted.</summary>
    public async Task ForgetAsync(string tier)
    {
        await _one.WaitAsync(CancellationToken.None);
        try
        {
            (string Tier, string Test)[] struck;
            lock (_gate)
            {
                _forgotten.Add(tier);
                foreach (var id in _pending.Keys.Where(k => k.Tier == tier).ToArray()) _pending.Remove(id);
                struck = _closed ? [] : [.. _written.Where(w => w.Tier == tier)];
                _written.ExceptWith(struck);
            }
            if (struck.Length > 0) Append(struck.Select(s => new Line { Struck = true, Tier = s.Tier, Test = s.Test }));
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Reads the tree again and, when it is still the one the run began with, writes the passes noted before that.</summary>
    public async Task SettleAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            KeyValuePair<(string, string), KeptResult>[] ready;
            lock (_gate)
            {
                _settled = _time.GetUtcNow();
                if (_closed || Stopped is not null || _pending.Count == 0) return;
                ready = [.. _pending];
            }
            // Read after those tests ended: what they ran on is what the key names, or none of them is written.
            var now = await _tree(ct);
            lock (_gate)
            {
                // One that was refuted meanwhile is no longer waiting, and is not written.
                ready = [.. ready.Where(r => _pending.Remove(r.Key))];
                if (now != _treeAtStart)
                {
                    Stopped = "the tree changed while the run went on";
                    _pending.Clear();
                    return;
                }
                foreach (var (id, _) in ready) _written.Add(id);
            }
            Append(ready.Select(r => new Line
            {
                Tier = r.Value.Tier, Test = r.Value.Test, Seconds = r.Value.Seconds, Wall = r.Value.Wall, Run = r.Value.Run, At = r.Value.At, Inputs = r.Value.Inputs,
                Squeezed = r.Value.Squeezed ? true : null,
            }));
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The run came to its end: nothing is left to go on from.</summary>
    public async Task EndedAsync()
    {
        await _one.WaitAsync(CancellationToken.None);
        try
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _pending.Clear();
                _written.Clear();
            }
            _file.SetLength(0);
            _file.Flush(flushToDisk: true);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Gives the notes back to the next run of the same inputs, as they are on disk.</summary>
    public async ValueTask DisposeAsync()
    {
        await _one.WaitAsync(CancellationToken.None);
        try
        {
            lock (_gate) _closed = true;
            await _file.DisposeAsync();
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Removes the notes in <paramref name="directory"/> nothing has written for <see cref="MaxAge"/> and nobody holds.</summary>
    public static void Prune(string directory, DateTimeOffset now)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.GetFiles(directory, "*.jsonl"))
        {
            try
            {
                if (now - File.GetLastWriteTimeUtc(path) <= MaxAge) continue;
                using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                // Held by a run, or gone already.
            }
        }
    }

    private void Append(IEnumerable<Line> lines)
    {
        var text = new StringBuilder();
        foreach (var line in lines) text.Append(JsonSerializer.Serialize(line, LineJson.Default.Line)).Append('\n');
        try
        {
            _file.Write(Encoding.UTF8.GetBytes(text.ToString()));
            _file.Flush(flushToDisk: true);
        }
        catch (IOException e)
        {
            // Never the run's failure. What is there may now lack a strike, so nothing is gone on from.
            lock (_gate)
            {
                Stopped = e.Message;
                _pending.Clear();
                _written.Clear();
            }
            _file.SetLength(0);
        }
    }

    // The passes noted, less those struck out, and where the last whole line ends: what follows it was cut off.
    private static (ImmutableArray<KeptResult> Kept, long End) Read(FileStream file)
    {
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        var kept = new Dictionary<(string, string), KeptResult>();
        var end = 0;
        while (Array.IndexOf(bytes, (byte)'\n', end) is var stop and >= 0)
        {
            Line? line;
            try
            {
                line = JsonSerializer.Deserialize(bytes.AsSpan(end, stop - end), LineJson.Default.Line);
            }
            catch (JsonException)
            {
                break;
            }
            if (line is not { Tier: { } tier, Test: { } test }) break;
            if (line.Struck == true) kept.Remove((tier, test));
            else if (line is { Run: { } run, At: { } at, Wall: { } wall })
                kept[(tier, test)] = new KeptResult(tier, test, line.Seconds, wall, run, at, line.Inputs) { Squeezed = line.Squeezed is true };
            else break;
            end = stop + 1;
        }
        return ([.. kept.Values], end);
    }

    private sealed record Line
    {
        public string? Tier { get; init; }
        public string? Test { get; init; }
        public double? Seconds { get; init; }
        public double? Wall { get; init; }
        public bool? Squeezed { get; init; }
        public string? Run { get; init; }
        public DateTimeOffset? At { get; init; }
        public string? Inputs { get; init; }
        public bool? Struck { get; init; }
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(Line))]
    private sealed partial class LineJson : JsonSerializerContext;
}
