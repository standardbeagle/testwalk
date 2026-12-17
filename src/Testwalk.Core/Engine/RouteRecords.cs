using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// One request a tier's tests made, as its route record gave it: the test that made it (null for
/// one made outside a test, which no test is charged), the method, the path with its ids turned into
/// <c>{id}</c> (<see cref="RouteRecords.Route"/>), the milliseconds until its response's headers,
/// the record's line in the file, and what the request cost the database, when the record says.
/// </summary>
public sealed record RouteRecord(int Line, string? Test, string Method, string Route, double Ms, QueryCounts? Counts = null);

/// <summary>
/// What one request cost the database, counted by the project's test host: the statements that read
/// or wrote rows, the rows they read and wrote, those that wrote, and the reads that repeated one
/// the request had already made with the same text and parameters.
/// </summary>
public sealed record QueryCounts(long Statements, long RowsRead, long RowsWritten, long WriteStatements, long RepeatReads)
{
    public long Reads => Statements - WriteStatements;
}

/// <summary>
/// The one reader of a tier's route records (<c>WORKTRACK_TEST_ROUTES</c>): one JSON object per
/// line with exactly <c>test</c>, <c>method</c>, <c>path</c> and <c>ms</c>, and either all of a
/// request's query counts or none. A line that is not that, or whose counts contradict themselves,
/// is <see cref="CheckUnreadableException"/> naming the line: a judge over records it had to guess
/// at would judge the guess. Blank lines are skipped; a tier whose tests wrote none has no file.
/// </summary>
public static partial class RouteRecords
{
    public const string FileName = "routes.jsonl";

    /// <summary>The response header a project's test host puts a request's counts in, as one JSON object, for the adapters to copy into its record.</summary>
    public const string QueryCountsHeader = "x-worktrack-query-cost";

    private static readonly string[] Keys = ["test", "method", "path", "ms"];
    private static readonly string[] CountKeys = ["statements", "rows_read", "rows_written", "write_statements", "repeat_reads"];

    /// <summary>Every record in <paramref name="path"/>, in file order; none when there is no file.</summary>
    public static ImmutableArray<RouteRecord> Read(string path)
    {
        if (!File.Exists(path)) return [];
        var records = ImmutableArray.CreateBuilder<RouteRecord>();
        var line = 0;
        foreach (var text in File.ReadLines(path))
        {
            line++;
            if (string.IsNullOrWhiteSpace(text)) continue;
            records.Add(Parse(text, line));
        }
        return records.ToImmutable();
    }

    /// <summary>
    /// The route a path is: each segment of digits, a UUID, a ULID, or 16 or more hex characters
    /// becomes <c>{id}</c>, so one route's records group across the ids its requests carried.
    /// </summary>
    public static string Route(string path)
    {
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
            if (IdSegment().IsMatch(segments[i])) segments[i] = "{id}";
        return string.Join('/', segments);
    }

    private static RouteRecord Parse(string text, int line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException e)
        {
            throw Unreadable(line, $"is not JSON: {e.Message}");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Unreadable(line, $"is a JSON {root.ValueKind.ToString().ToLowerInvariant()}, not an object");
            var names = root.EnumerateObject().Select(p => p.Name).ToArray();
            var counted = names.Length == Keys.Length + CountKeys.Length && CountKeys.All(names.Contains);
            if ((names.Length != Keys.Length && !counted) || !Keys.All(names.Contains))
                throw Unreadable(line, $"has the keys {string.Join(", ", names)}, not exactly {string.Join(", ", Keys)}, with or without all of {string.Join(", ", CountKeys)}");

            var test = root.GetProperty("test") switch
            {
                { ValueKind: JsonValueKind.Null } => null,
                { ValueKind: JsonValueKind.String } s when s.GetString() is { Length: > 0 } name => name,
                _ => throw Unreadable(line, "gives test as neither a test's name nor null"),
            };
            var method = root.GetProperty("method") is { ValueKind: JsonValueKind.String } m && m.GetString() is { Length: > 0 } verb
                ? verb
                : throw Unreadable(line, "gives no method");
            var path = root.GetProperty("path") is { ValueKind: JsonValueKind.String } p && p.GetString() is { } raw && raw.StartsWith('/')
                ? raw
                : throw Unreadable(line, "gives a path that does not start with /");
            var ms = root.GetProperty("ms") is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var value) && value >= 0 && double.IsFinite(value)
                ? value
                : throw Unreadable(line, "gives ms as no number of milliseconds at least 0");
            return new RouteRecord(line, test, method, Route(path), ms, counted ? CountsOf(root, line) : null);
        }
    }

    private static QueryCounts CountsOf(JsonElement root, int line)
    {
        var counts = new QueryCounts(Count(root, "statements", line), Count(root, "rows_read", line), Count(root, "rows_written", line),
            Count(root, "write_statements", line), Count(root, "repeat_reads", line));
        if (counts.WriteStatements > counts.Statements)
            throw Unreadable(line, $"counts {counts.WriteStatements} write statements among its {counts.Statements} statements");
        if (counts.RepeatReads > counts.Reads)
            throw Unreadable(line, $"counts {counts.RepeatReads} repeat reads among its {counts.Reads} reads");
        if (counts.RowsWritten > 0 && counts.WriteStatements == 0)
            throw Unreadable(line, $"counts {counts.RowsWritten} rows written by no write statement");
        if (counts.RowsRead > 0 && counts.Reads == 0)
            throw Unreadable(line, $"counts {counts.RowsRead} rows read by no read");
        return counts;
    }

    private static long Count(JsonElement root, string key, int line) =>
        root.GetProperty(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var value) && value >= 0
            ? value
            : throw Unreadable(line, $"gives {key} as no whole number at least 0");

    private static CheckUnreadableException Unreadable(int line, string why) =>
        new($"{FileName} line {line.ToString(CultureInfo.InvariantCulture)} {why}");

    // Digits; a UUID; a ULID (Crockford base32, 26 characters, the first 0-7 since 48 bits of time lead); 16 or more hex characters.
    [GeneratedRegex("^(?:[0-9]+|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-7][0-9A-HJKMNP-TV-Za-hjkmnp-tv-z]{25}|[0-9a-fA-F]{16,})$")]
    private static partial Regex IdSegment();
}
