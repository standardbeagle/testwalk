using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Testwalk.Scheduling;

/// <summary>
/// What testwalk remembers of one test, per tier: its recent results (newest last, <c>P</c> pass, <c>F</c>
/// fail, <c>S</c> skip, <c>K</c> a flake: failed, then passed run alone), its mean seconds, its source file,
/// and when it was last seen and last failed.
/// </summary>
public sealed record TestRecord(
    string Tier, string Id, string? File, string Recent, double MeanSeconds, int Runs,
    DateTimeOffset LastSeen, DateTimeOffset? LastFail, int FlakeMarks)
{
    /// <summary>A test is a known flake once it has failed and then passed alone, until it has passed this many times in a row.</summary>
    public bool IsFlake => FlakeMarks > 0;

    /// <summary>The cores that the tool process it runs in keeps busy (<see cref="Drivers.ToolCost.Cores"/>); null when never measured.</summary>
    public double? Cores { get; init; }

    /// <summary>The most memory that process and those below it held, in MB; null when never measured.</summary>
    public int? MemMb { get; init; }
}

/// <summary>One result to remember: the test, its tier and file, its outcome and seconds, and whether it was a flake.</summary>
public sealed record TestObservation(string Tier, string Id, string? File, char Outcome, double? Seconds)
{
    /// <summary>What the tool process that ran it took; null when that was not measured, or it ran the test alone, as a retry.</summary>
    public Drivers.ToolCost? Cost { get; init; }
}

/// <summary>
/// The repository's test history: a bounded store that prunes itself. One JSON file per repository under
/// <c>~/.local/state/testwalk/history/</c>, keyed by the repository's root commit (so every worktree and clone
/// of a project shares it) or, outside git, by its path. A record keeps its last <see cref="MaxRecent"/>
/// results; a test not seen for <see cref="MaxAge"/> is dropped, and past <see cref="MaxTests"/> records the
/// least recently seen go. A run merges what it saw under an exclusive lock, so two runs of one repository
/// never lose each other's results. History is advice for the scheduler: a store that cannot be read is
/// started afresh, never a reason to fail a run.
/// </summary>
public sealed partial class TestHistory
{
    public const int MaxRecent = 20;
    public const int MaxTests = 50_000;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(45);

    /// <summary>A flake mark is cleared after this many passes in a row.</summary>
    public const int FlakeClearsAfter = 30;

    private readonly Dictionary<(string Tier, string Id), TestRecord> _records;

    private TestHistory(Dictionary<(string, string), TestRecord> records) => _records = records;

    public static TestHistory Empty => new([]);

    public int Count => _records.Count;

    public IEnumerable<TestRecord> Records => _records.Values;

    public TestRecord? Find(string tier, string id) => _records.GetValueOrDefault((tier, id));

    /// <summary>The directory every repository's history file is kept in, under <paramref name="home"/>.</summary>
    public static string DirectoryUnder(string home) => Path.Combine(home, ".local", "state", "testwalk", "history");

    /// <summary>The file for the repository whose identity is <paramref name="key"/> (its root commit, or its path).</summary>
    public static string FileFor(string directory, string key) =>
        Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16] + ".json");

    public static TestHistory Load(string path)
    {
        if (!System.IO.File.Exists(path)) return Empty;
        try
        {
            var stored = JsonSerializer.Deserialize(System.IO.File.ReadAllBytes(path), StoredJson.Default.Stored);
            if (stored?.Tests is null) return Empty;
            return new(stored.Tests.ToDictionary(r => (r.Tier, r.Id)));
        }
        catch (Exception e) when (e is JsonException or IOException or NotSupportedException)
        {
            return Empty;
        }
    }

    /// <summary>
    /// Merges <paramref name="seen"/> into the history at <paramref name="path"/> under its lock, prunes it,
    /// and writes it whole (a temporary file renamed over it). Returns the history as written.
    /// </summary>
    public static async Task<TestHistory> RecordAsync(string path, IReadOnlyCollection<TestObservation> seen, DateTimeOffset now,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var held = await LockAsync(path + ".lock", ct);
        var history = Load(path);
        foreach (var observation in seen) history.Observe(observation, now);
        history.Prune(now);
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        await using (var file = System.IO.File.Create(temp))
            await JsonSerializer.SerializeAsync(file, new Stored(1, [.. history._records.Values]), StoredJson.Default.Stored, ct);
        System.IO.File.Move(temp, path, overwrite: true);
        return history;
    }

    /// <summary>Adds one result to its record (made when the test is new).</summary>
    public void Observe(TestObservation o, DateTimeOffset now)
    {
        var key = (o.Tier, o.Id);
        var record = _records.GetValueOrDefault(key)
            ?? new TestRecord(o.Tier, o.Id, o.File, "", 0, 0, now, null, 0);
        var recent = record.Recent + o.Outcome;
        if (recent.Length > MaxRecent) recent = recent[^MaxRecent..];
        var runs = record.Runs;
        var mean = record.MeanSeconds;
        if (o.Seconds is { } seconds && o.Outcome != 'S')
        {
            // A moving mean over the last runs: recent durations count most, and one slow outlier fades.
            runs++;
            var weight = Math.Max(1.0 / Math.Min(runs, 10), 0.1);
            mean = runs == 1 ? seconds : mean + (seconds - mean) * weight;
        }
        var flakes = record.FlakeMarks;
        if (o.Outcome == 'K') flakes = Math.Max(1, flakes + 1);
        else if (flakes > 0 && recent.Length >= FlakeClearsAfter && recent[^FlakeClearsAfter..].All(c => c == 'P')) flakes = 0;
        _records[key] = record with
        {
            File = o.File ?? record.File,
            Recent = recent,
            MeanSeconds = mean,
            Runs = runs,
            LastSeen = now,
            LastFail = o.Outcome is 'F' or 'K' ? now : record.LastFail,
            FlakeMarks = flakes,
            Cores = o.Cost is { } cost ? Eased(record.Cores, Math.Round(cost.Cores, 3)) : record.Cores,
            MemMb = o.Cost?.MemMb is { } mem ? (int)Eased(record.MemMb, mem) : record.MemMb,
        };
    }

    // What a group is booked with rises at once and falls by half: one booked for too little slows the others, one for too much only waits.
    private static double Eased(double? before, double now) => before is { } old && old > now ? (old + now) / 2 : now;

    /// <summary>Drops what was not seen for <see cref="MaxAge"/>, then the least recently seen past <see cref="MaxTests"/>.</summary>
    public void Prune(DateTimeOffset now)
    {
        foreach (var stale in _records.Where(r => now - r.Value.LastSeen > MaxAge).Select(r => r.Key).ToArray()) _records.Remove(stale);
        if (_records.Count <= MaxTests) return;
        foreach (var old in _records.OrderBy(r => r.Value.LastSeen).Take(_records.Count - MaxTests).Select(r => r.Key).ToArray())
            _records.Remove(old);
    }

    // The lock is held only for a read, a merge and a write; a run waiting for another backs off and tries again.
    internal static async Task<FileStream> LockAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), ct);   // back-off: another run holds the lock
            }
        }
    }

    private sealed record Stored(int Version, ImmutableArray<TestRecord> Tests);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(Stored))]
    private sealed partial class StoredJson : JsonSerializerContext;
}
