using System.Collections.Immutable;
using System.Text.Json;
using Testwalk.Config;
using Testwalk.Reports;

namespace Testwalk.Ranking;

/// <summary>What the traces of a run with a fault say: which are not explained any more, of how many that were explained without it and say something with it.</summary>
public sealed record TraceKills(ImmutableArray<string> By, int Judged);

/// <summary>
/// The runs a kill matrix is made of, as folders of one folder: <c>none</c> (and <c>none-2</c>, <c>none-again</c>, ...)
/// holds the reports of a run without a fault, every other folder those of a run with the fault it is named for. Reports
/// are TRX or JUnit files at the folder's top. An <c>explain.json</c> beside them is what <c>statewalk explain --json</c>
/// said of the traces of that run, or of the traces without a fault against a variant of the model.
/// </summary>
public sealed record KillRuns(
    ImmutableArray<IReadOnlyDictionary<string, SeenTest>> Without, ImmutableArray<FaultRun> With, ImmutableDictionary<string, TraceKills> Traces)
{
    public const string NoFault = "none";
    public const string TraceFile = "explain.json";

    /// <summary>Reads the runs under <paramref name="folder"/>; a run without a fault that has no results, or a report of one that does not read, is <see cref="CheckUnreadableException"/>.</summary>
    public static KillRuns Read(string folder)
    {
        var folders = Directory.GetDirectories(folder).Order(StringComparer.Ordinal).ToArray();
        var without = folders.Where(IsNoFault).ToArray();
        if (without.Length == 0) throw new CheckUnreadableException($"{folder} has no folder '{NoFault}' with the reports of a run without a fault");
        var baseline = without.Where(f => !HoldsOnlyTraces(f)).Select(path => ReadReports(path) is { Count: > 0 } tests ? tests
            : throw new CheckUnreadableException($"{path} has no results of a run without a fault")).ToImmutableArray();
        var explained = ExplainedInAll(without);

        var runs = ImmutableArray.CreateBuilder<FaultRun>();
        var traces = ImmutableDictionary.CreateBuilder<string, TraceKills>(StringComparer.Ordinal);
        foreach (var path in folders.Where(f => !IsNoFault(f)))
        {
            var fault = Path.GetFileName(path);
            try
            {
                var tests = ReadReports(path);
                runs.Add(new FaultRun(fault, tests, tests.Values.Any(t => t.Outcome != Seen.Unknown) ? null : "its reports show no test that ran"));
            }
            catch (TestReportUnreadableException e)
            {
                runs.Add(new FaultRun(fault, new Dictionary<string, SeenTest>(), e.Message));
            }
            if (ReadTraces(path) is not { } said) continue;
            var judged = said.Where(t => t.Value != Seen.Unknown && explained.Contains(t.Key)).ToArray();
            traces[fault] = new([.. judged.Where(t => t.Value == Seen.Failed).Select(t => t.Key).Order(StringComparer.Ordinal)], judged.Length);
        }
        return new(baseline, runs.ToImmutable(), traces.ToImmutable());
    }

    private static bool IsNoFault(string path) => Path.GetFileName(path) is var name && (name == NoFault || name.StartsWith(NoFault + "-", StringComparison.Ordinal));

    private static bool HoldsOnlyTraces(string folder) => Directory.GetFiles(folder) is [var only] && Path.GetFileName(only) == TraceFile;

    // A name reported more than once (two frameworks, a repeated row) failed when any report says so, and takes the time of all.
    private static IReadOnlyDictionary<string, SeenTest> ReadReports(string folder) =>
        new[] { TestReport.Trx, TestReport.Junit }.SelectMany(format => TestReports.Read(format, folder))
            .GroupBy(c => c.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new SeenTest(
                Worst(g.Select(c => c.Outcome switch { TestOutcome.Passed => Seen.Passed, TestOutcome.Failed => Seen.Failed, _ => Seen.Unknown })),
                g.Any(c => c.Duration is not null) ? g.Sum(c => c.Duration?.TotalSeconds ?? 0) : null, g.Count()), StringComparer.Ordinal);

    private static Seen Worst(IEnumerable<Seen> seen)
    {
        var all = seen.ToArray();
        return all.Contains(Seen.Failed) ? Seen.Failed : all.Contains(Seen.Unknown) ? Seen.Unknown : Seen.Passed;
    }

    private static HashSet<string> ExplainedInAll(string[] folders)
    {
        var said = folders.Select(ReadTraces).OfType<IReadOnlyDictionary<string, Seen>>().ToArray();
        return said.Length == 0 ? [] : said[0].Keys.Where(n => said.All(s => s.GetValueOrDefault(n, Seen.Unknown) == Seen.Passed)).ToHashSet(StringComparer.Ordinal);
    }

    // An explained trace passed; one that is broken, or that no path explains, failed. A search that gave up, a trace that
    // was not judged and an empty one say nothing.
    private static IReadOnlyDictionary<string, Seen>? ReadTraces(string folder)
    {
        var path = Path.Combine(folder, TraceFile);
        if (!File.Exists(path)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.GetProperty("schema").GetString() != "statewalk.explain/1") throw new CheckUnreadableException($"{path} is not what statewalk explain --json prints (statewalk.explain/1)");
            return root.GetProperty("traces").EnumerateArray()
                .GroupBy(t => t.GetProperty("name").GetString() ?? throw new CheckUnreadableException($"{path} has a trace without a name"), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => Worst(g.Select(Said)), StringComparer.Ordinal);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new CheckUnreadableException($"{path} does not read: {e.Message}");
        }
    }

    private static Seen Said(JsonElement trace) => trace.GetProperty("outcome").GetString() switch
    {
        "explained" => Seen.Passed,
        "broken" => Seen.Failed,
        "not_explained" when !trace.GetProperty("groups").EnumerateArray().Any(g => g.GetProperty("gaveUp").GetBoolean()) => Seen.Failed,
        _ => Seen.Unknown,
    };
}
