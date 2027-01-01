using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Testwalk.Engine;

namespace Testwalk.Scheduling;

/// <summary>
/// What a run was asked to run: <see cref="Run"/>, <see cref="Fast"/> or <see cref="Reached"/>, the tiers <c>--tier</c> named (null
/// when it named none), and how many items <c>--select</c> had. The items are counted only: one is often a failing test's name.
/// </summary>
public sealed record RunSelection(string Mode, ImmutableArray<string>? Tiers, int Selected)
{
    public const string Run = "run", Fast = "fast", Reached = "reached";

    /// <summary>Whether each tier that ran was asked for whole, so that its times and counts compare with another such run's.</summary>
    [JsonIgnore]
    public bool WholeTiers => Mode == Run && Selected == 0;
}

/// <summary>
/// What is known of a run before it starts: its selection, the commit, its base and whether the tree differed from the commit,
/// the tiers it leaves out, and the <see cref="File"/> its record goes to (null writes none, and the summary still has it).
/// </summary>
public sealed record RunAsked(RunSelection Selection, string? Commit, string? Base, bool? Dirty, ImmutableArray<TierNotRun> NotRun, string? File);

/// <summary>One tier of a run: its result, its counts, its tests' summed seconds and its wall clock, what <c>--reached</c> left out of it, and the seconds from testwalk's start until its first and last failure were told.</summary>
public sealed record TierRecord(string Name, string Result, int Tests, int Passed, int Failed, int Skipped, int Flaky, double Seconds, double WallSeconds, int? LeftOut,
    double? FirstFailureSeconds, double? LastFailureSeconds)
{
    /// <summary>The processor time of all that the tier started; null where it was not measured.</summary>
    public double? ProcessorSeconds { get; init; }
}

/// <summary>How many of the run's models were driven, undriven and concepts (<see cref="Models.ModelStanding"/>).</summary>
public sealed record ModelCounts(int Driven, int Undriven, int Concept);

/// <summary>One run as its line says it. It names no test. What is not known is null.</summary>
public sealed record RunRecord(
    string Schema, DateTimeOffset Time, string Run, string? Commit, string? Base, bool? Dirty, string Testwalk, string? Statewalk,
    string Host, int Cores, RunSelection Selection, string Result, double WallSeconds, ImmutableArray<TierRecord> Tiers,
    ImmutableArray<TierNotRun> NotRun, ModelCounts? Models, int? PeakMemoryMb,
    double? FirstFailureSeconds, double? LastFailureSeconds);

/// <summary>
/// The repository's runs over time: one JSON line per run in a file beside its <see cref="TestHistory"/>. A run appends its line
/// under an exclusive lock, so runs side by side keep each other's; past <see cref="MaxBytes"/> the oldest lines go, down to three
/// quarters of it. A line that does not read is passed over and counted.
/// </summary>
public static partial class RunHistory
{
    public const string Schema = "testwalk.run/1";
    public const long MaxBytes = 4L * 1024 * 1024;

    private static readonly RecordJson Written = new(new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    [JsonSerializable(typeof(RunRecord))]
    private sealed partial class RecordJson : JsonSerializerContext;

    /// <summary>The file of the repository whose identity is <paramref name="key"/>, beside its test history.</summary>
    public static string FileFor(string directory, string key) => Path.ChangeExtension(TestHistory.FileFor(directory, key), ".runs.jsonl");

    /// <summary>The record as the summary holds it: the same object as the line.</summary>
    public static JsonNode Json(RunRecord record) => JsonSerializer.SerializeToNode(record, Written.RunRecord)!;

    public static async Task AppendAsync(string path, RunRecord record, CancellationToken ct, long maxBytes = MaxBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(record, Written.RunRecord), (byte)'\n'];
        await using var held = await TestHistory.LockAsync(path + ".lock", ct);
        long length;
        await using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            if (file.Length > 0)
            {
                // A writer that was killed, or a hand, may have left a line without its end: it must not swallow this one.
                file.Seek(-1, SeekOrigin.End);
                if (file.ReadByte() != '\n') line = [(byte)'\n', .. line];
            }
            file.Seek(0, SeekOrigin.End);
            await file.WriteAsync(line, ct);
            length = file.Length;
        }
        if (length > maxBytes) await TrimAsync(path, maxBytes / 4 * 3, ct);
    }

    /// <summary>
    /// Every run in the file at <paramref name="path"/>, oldest first, and how many lines did not read. A run that is there twice
    /// (its line was brought from another machine again) is read once.
    /// </summary>
    public static async Task<(ImmutableArray<RunRecord> Runs, int Unread)> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return ([], 0);
        var runs = new Dictionary<string, RunRecord>(StringComparer.Ordinal);
        var unread = 0;
        // Shared with a run that appends or trims meanwhile.
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            if (Parse(line) is { } run) runs.TryAdd(run.Run, run);
            else unread++;
        }
        return ([.. runs.Values.OrderBy(r => r.Time).ThenBy(r => r.Run, StringComparer.Ordinal)], unread);
    }

    private static RunRecord? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, Written.RunRecord) is { Schema: Schema, Run: not null, Host: not null, Selection: not null, Tiers.IsDefault: false } run
                ? run : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The newest lines that fit, written beside the file and renamed over it; the newest one stays whatever its size.
    private static async Task TrimAsync(string path, long keep, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var from = bytes.AsSpan(0, bytes.Length - 1).LastIndexOf((byte)'\n') + 1;
        while (from > 0)
        {
            var before = bytes.AsSpan(0, from - 1).LastIndexOf((byte)'\n') + 1;
            if (bytes.Length - before > keep) break;
            from = before;
        }
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        await File.WriteAllBytesAsync(temp, bytes[from..], ct);
        File.Move(temp, path, overwrite: true);
    }
}
