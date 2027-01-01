using System.Collections.Immutable;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Testwalk.Drivers;
using Testwalk.Git;
using Testwalk.Reports;

namespace Testwalk.Scheduling;

/// <summary>
/// A tier's runs on one machine with one number of cores, as times are only comparable there: how many, how many of them failed
/// or could not be judged, the medians of those that passed (null when none did), the tests of the newest, the flakes of all, and how soon the failed ones told it.
/// </summary>
public sealed record TierCourse(string Tier, string Host, int Cores, int Runs, int Failed, int NotJudged, double? MedianWallSeconds,
    double? MedianSeconds, int Tests, int Flakes, FailureMedians Failures)
{
    /// <summary>The median, over the runs that passed, of the cores that all the tier started kept busy; null when none measured it.</summary>
    public double? MedianCoresUsed { get; init; }

    /// <summary>The courses of <paramref name="runs"/>, given oldest first.</summary>
    public static ImmutableArray<TierCourse> Of(IEnumerable<RunRecord> runs) =>
    [
        .. runs.SelectMany(r => r.Tiers.Select(t => (Run: r, Tier: t))).GroupBy(x => (x.Tier.Name, x.Run.Host, x.Run.Cores)).Select(g =>
        {
            var passed = g.Where(x => x.Tier.Result == "ok").ToArray();
            var failed = g.Count(x => x.Tier.Result == "fail");
            return new TierCourse(g.Key.Name, g.Key.Host, g.Key.Cores, g.Count(), failed, g.Count() - passed.Length - failed,
                Median(passed.Select(x => x.Tier.WallSeconds)), Median(passed.Select(x => x.Tier.Seconds)), g.Last().Tier.Tests, g.Sum(x => x.Tier.Flaky),
                FailureMedians.Of(g.Select(x => (x.Tier.Result, x.Tier.FirstFailureSeconds, x.Tier.LastFailureSeconds))))
            {
                MedianCoresUsed = Median(passed.Where(x => x.Tier is { ProcessorSeconds: not null, WallSeconds: >= 1 })
                    .Select(x => x.Tier.ProcessorSeconds!.Value / x.Tier.WallSeconds)),
            };
        }),
    ];

    internal static double? Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        if (sorted.Length == 0) return null;
        var middle = sorted.Length / 2;
        return Math.Round(sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2, 3);
    }
}

/// <summary>
/// The median seconds from testwalk's start until the first and the last failure were told, over <see cref="RedRuns"/>: the failed runs
/// whose record has those times (an older testwalk's has none).
/// </summary>
public sealed record FailureMedians(int RedRuns, double? MedianFirstSeconds, double? MedianLastSeconds)
{
    public static FailureMedians Of(IEnumerable<(string Result, double? First, double? Last)> runs)
    {
        var red = runs.Where(r => r is { Result: "fail", First: not null, Last: not null }).ToArray();
        return new(red.Length, TierCourse.Median(red.Select(r => r.First!.Value)), TierCourse.Median(red.Select(r => r.Last!.Value)));
    }
}

/// <summary>The runs, all their tiers together, on one machine with one number of cores, and how soon the failed ones told it.</summary>
public sealed record RunCourse(string Host, int Cores, int Runs, FailureMedians Failures)
{
    public static ImmutableArray<RunCourse> Of(IEnumerable<RunRecord> runs) =>
    [
        .. runs.GroupBy(r => (r.Host, r.Cores)).Select(g => new RunCourse(g.Key.Host, g.Key.Cores, g.Count(),
            FailureMedians.Of(g.Select(r => (r.Result, r.FirstFailureSeconds, r.LastFailureSeconds))))),
    ];
}

/// <summary>
/// <c>testwalk stats [--json] [--since &lt;ref|date&gt;]</c>: the repository's recorded runs (<see cref="RunHistory"/>) per tier, and
/// with a ref that commit's runs against HEAD's. <c>testwalk stats --at &lt;ref&gt;...</c> prints the commands that measure an older
/// commit in a checkout of its own. Neither starts a run or changes anything.
/// </summary>
public static partial class StatsCommand
{
    private const string Takes = "stats takes --json and --since <ref|date>, or --at <ref>...";

    private static readonly string[] Dates = ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssK"];

    /// <summary>One commit's side of a comparison; <see cref="Dirty"/> of its runs had a changed tree and are not in it.</summary>
    private sealed record Side(string Commit, int Runs, int Dirty, ImmutableArray<TierCourse> Tiers);

    private sealed record Sides(Side Before, Side After);

    private sealed record Answer(string Schema, string File, DateTimeOffset? Since, int Runs, int PartRuns, int UnreadLines,
        ImmutableArray<RunCourse> WholeRuns, ImmutableArray<TierCourse> Tiers, Sides? Compare);

    private static readonly AnswerJson Written = new(new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    });

    [JsonSerializable(typeof(Answer))]
    private sealed partial class AnswerJson : JsonSerializerContext;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string repo, string home, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string? since = null;
        var json = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--json") json = true;
            else if (args[i] == "--since" && since is null && i + 1 < args.Count) since = args[++i];
            else if (args[i] == "--at" && i == 0 && args.Count > 1) return await AtAsync([.. args.Skip(1)], repo, stdout, stderr, ct);
            else return await UsageAsync(stderr, Takes);
        }

        DateTimeOffset? from = null;
        string? commit = null;
        if (since is not null)
        {
            if (DateTimeOffset.TryParseExact(since, Dates, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) from = date;
            else if (await ChangeContext.CommitOfAsync(repo, since, ct) is { } named) (commit, from) = named;
            else return await UsageAsync(stderr, $"--since '{since}' is no date (2026-12-30, in UTC) and no commit of this repository");
        }
        var file = RunHistory.FileFor(TestHistory.DirectoryUnder(home), await ChangeContext.RepositoryKeyAsync(repo, ct));
        var (all, unread) = await RunHistory.ReadAsync(file, ct);
        ImmutableArray<RunRecord> whole = [.. all.Where(r => r.Selection.WholeTiers)];
        // The named commit's own runs belong to it, whenever they were made.
        bool InTime(RunRecord run) => from is null || run.Time >= from || run.Commit == commit && commit is not null;
        ImmutableArray<RunRecord> runs = [.. whole.Where(InTime)];
        var parts = all.Count(InTime) - runs.Length;
        var tiers = TierCourse.Of(runs);
        var together = RunCourse.Of(runs);
        (Side Before, Side After)? compared = commit is not null && (await ChangeContext.CommitOfAsync(repo, "HEAD", ct))?.Commit is { } head && head != commit
            ? (SideOf(whole, commit), SideOf(whole, head)) : null;

        if (json)
        {
            await stdout.WriteLineAsync(JsonSerializer.Serialize(new Answer("testwalk.stats/1", file, from, runs.Length, parts, unread, together, tiers,
                compared is { } c ? new(c.Before, c.After) : null), Written.Answer));
            return CheckExitCodes.Pass;
        }
        await stdout.WriteLineAsync($"{runs.Length} runs{(from is { } start ? $" since {start.UtcDateTime:yyyy-MM-dd HH:mm} UTC" : "")} ({file})");
        if (parts > 0) await stdout.WriteLineAsync($"{parts} more ran a part (fast, --reached or --select) and are not counted");
        if (unread > 0) await stdout.WriteLineAsync($"{unread} lines of the file do not read and are passed over");
        if (!tiers.IsEmpty)
        {
            await stdout.WriteLineAsync("Medians are of the runs that passed.");
            await TableAsync(stdout, [["tier", "host", "cores", "runs", "failed", "not judged", "median wall", "median tests' time", "cores used", "tests", "flakes"],
                .. tiers.Select(t => (string[])[t.Tier, t.Host, $"{t.Cores}", $"{t.Runs}", $"{t.Failed}", $"{t.NotJudged}", Seconds(t.MedianWallSeconds),
                    Seconds(t.MedianSeconds), t.MedianCoresUsed is { } used ? string.Create(CultureInfo.InvariantCulture, $"{used:0.0}") : "-", $"{t.Tests}", $"{t.Flakes}"])]);
        }
        ImmutableArray<string[]> red =
        [
            .. together.Where(r => r.Failures.RedRuns > 0).Select(r => RedRow("(run)", r.Host, r.Cores, r.Failures)),
            .. tiers.Where(t => t.Failures.RedRuns > 0).Select(t => RedRow(t.Tier, t.Host, t.Cores, t.Failures)),
        ];
        if (!red.IsEmpty)
        {
            await stdout.WriteLineAsync();
            await stdout.WriteLineAsync("From testwalk's start until a red run told its first and its last failure, medians of the red runs that recorded it.");
            await TableAsync(stdout, [["tier", "host", "cores", "red runs", "median first failure", "median last failure"], .. red]);
        }
        if (compared is { } sides) await CompareAsync(stdout, sides.Before, sides.After);
        return CheckExitCodes.Pass;
    }

    private static string[] RedRow(string name, string host, int cores, FailureMedians failures) =>
        [name, host, $"{cores}", $"{failures.RedRuns}", Seconds(failures.MedianFirstSeconds), Seconds(failures.MedianLastSeconds)];

    private static Side SideOf(ImmutableArray<RunRecord> runs, string commit)
    {
        var there = runs.Where(r => r.Commit == commit).ToArray();
        var clean = there.Where(r => r.Dirty == false).ToArray();
        return new(commit, clean.Length, there.Length - clean.Length, TierCourse.Of(clean));
    }

    private static async Task CompareAsync(TextWriter stdout, Side before, Side after)
    {
        await stdout.WriteLineAsync();
        await stdout.WriteLineAsync($"{before.Commit[..12]} -> {after.Commit[..12]} (HEAD), runs on an unchanged tree");
        foreach (var side in new[] { before, after })
        {
            if (side.Dirty > 0) await stdout.WriteLineAsync($"{side.Dirty} runs of {side.Commit[..12]} had a changed tree and are not compared");
            if (side.Runs == 0) await stdout.WriteLineAsync($"no run of {side.Commit[..12]} to compare; `testwalk stats --at {side.Commit[..12]}` says how to make one");
        }
        static (string, string, int) Key(TierCourse t) => (t.Tier, t.Host, t.Cores);
        var was = before.Tiers.ToDictionary(Key);
        var now = after.Tiers.ToDictionary(Key);
        if (was.Count + now.Count == 0) return;
        await TableAsync(stdout, [["tier", "host", "cores", "runs", "failed", "median wall", "change", "tests", "flakes"],
            .. was.Keys.Union(now.Keys).Select(key =>
            {
                var (b, a) = (was.GetValueOrDefault(key), now.GetValueOrDefault(key));
                string Both(Func<TierCourse, string> say) => $"{(b is null ? "-" : say(b))} -> {(a is null ? "-" : say(a))}";
                var change = b?.MedianWallSeconds is > 0 and var old && a?.MedianWallSeconds is { } then
                    ? string.Create(CultureInfo.InvariantCulture, $"{(then - old) / old * 100:+0;-0;0}%") : "-";
                return (string[])[key.Item1, key.Item2, $"{key.Item3}", Both(t => $"{t.Runs}"), Both(t => $"{t.Failed}"), Both(t => Seconds(t.MedianWallSeconds)),
                    change, Both(t => $"{t.Tests}"), Both(t => $"{t.Flakes}")];
            })]);
    }

    /// <summary>The commands that measure each ref, for a shell; a ref with no test file has none.</summary>
    private static async Task<int> AtAsync(ImmutableArray<string> refs, string repo, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (await ChangeContext.RootAsync(repo, ct) is not { } root) return await UsageAsync(stderr, "--at needs a git repository");
        var commits = new List<(string Ref, string Commit, DateTimeOffset At)>();
        foreach (var reference in refs)
        {
            if (await ChangeContext.CommitOfAsync(repo, reference, ct) is not { } named)
                return await UsageAsync(stderr, reference.StartsWith('-') ? Takes : $"--at '{reference}' is no commit of this repository");
            commits.Add((reference, named.Commit, named.At));
        }
        root = Path.GetFullPath(root);
        var prefix = (await GitRunner.RunAsync(repo, ["rev-parse", "--show-prefix"], ct)).Trim();
        foreach (var (reference, commit, at) in commits)
        {
            await stdout.WriteLineAsync($"# {reference}: {commit[..12]} of {at.UtcDateTime:yyyy-MM-dd}");
            var files = await GitRunner.RunAsync(repo, ["ls-tree", "--name-only", commit, "--", ModuleMap.TestwalkFileName, ModuleMap.FileName], ct);
            if (files.Trim().Length == 0)
            {
                await stdout.WriteLineAsync($"# it has no {ModuleMap.TestwalkFileName} here, so testwalk cannot measure it");
                continue;
            }
            var checkout = Path.Combine(Path.GetDirectoryName(root) ?? root, $"{Path.GetFileName(root)}-at-{commit[..12]}");
            await stdout.WriteLineAsync(Shell.Join(["git", "-C", root, "worktree", "add", "--detach", checkout, commit]));
            await stdout.WriteLineAsync($"(cd {Shell.Quote(Path.Combine(checkout, prefix))} && testwalk)   # more than once, for a median");
            await stdout.WriteLineAsync(Shell.Join(["git", "-C", root, "worktree", "remove", checkout]));
            await stdout.WriteLineAsync($"(cd {Shell.Quote(Path.GetFullPath(repo))} && testwalk stats --since {commit[..12]})");
        }
        return CheckExitCodes.Pass;
    }

    private static string Seconds(double? seconds) => seconds is { } s ? string.Create(CultureInfo.InvariantCulture, $"{s:0.00} s") : "-";

    // The first column to the left, as the names are, and the rest to the right.
    private static async Task TableAsync(TextWriter stdout, ImmutableArray<string[]> rows)
    {
        var widths = Enumerable.Range(0, rows[0].Length).Select(c => rows.Max(r => r[c].Length)).ToArray();
        foreach (var row in rows)
            await stdout.WriteLineAsync(string.Join("  ", row.Select((cell, c) => c == 0 ? cell.PadRight(widths[c]) : cell.PadLeft(widths[c]))));
    }

    private static async Task<int> UsageAsync(TextWriter stderr, string message)
    {
        await stderr.WriteLineAsync($"testwalk: {message}");
        return CheckExitCodes.Usage;
    }
}
