using System.Collections.Immutable;
using Testwalk.Drivers;

namespace Testwalk.Scheduling;

/// <summary>Why a test runs where it does in the order: the bucket it fell in, first match wins.</summary>
public enum Bucket
{
    /// <summary>No history: new, renamed, or in a file the change touched.</summary>
    Unknown,

    /// <summary>Failed in its recent runs, weighted by how recently.</summary>
    RecentFailure,

    /// <summary>
    /// Beside the changed code: its file in the directory of a changed file (a Go package's tests, a crate's
    /// src, a C++ module's tests). With no graph it is the change's nearest tests; with one, the changed package's
    /// own tests among everything that imports it.
    /// </summary>
    Near,

    /// <summary>Reached from the changed code through the driver's graph or the module map.</summary>
    Related,

    /// <summary>A known flake: run early and, when it fails, retried alone so it is labelled quickly.</summary>
    Flake,

    /// <summary>Everything else, longest first.</summary>
    Rest,
}

/// <summary>One test in the order: its bucket, its estimated chance of failing, its expected seconds and their ratio.</summary>
public sealed record ScheduledTest(DriverTest Test, Bucket Bucket, double FailChance, double Seconds)
{
    /// <summary>P(fail) per second of runtime: the order within a bucket, highest first (the rest's is by seconds).</summary>
    public double Score => FailChance / Math.Max(Seconds, MinSeconds);

    /// <summary>Whether the history has timed the test: one it has not is counted as long when batches are cut.</summary>
    public bool Known { get; init; } = true;

    /// <summary>The cores its group's tool process keeps busy, by the history; null when nobody measured it.</summary>
    public double? Cores { get; init; }

    /// <summary>The most memory that process held, in MB; null when nobody measured it.</summary>
    public int? MemMb { get; init; }

    public const double MinSeconds = 0.01;
}

/// <summary>What the scheduler knows beyond history: the files the change touched and the tests related to them.</summary>
public sealed record ScheduleContext(IReadOnlySet<string> ChangedFiles, IReadOnlySet<string> Related)
{
    public static ScheduleContext None { get; } = new(new HashSet<string>(), new HashSet<string>());

    /// <summary>The directories holding a changed file, the repository's root aside (a change to a root file is near nothing).</summary>
    public IReadOnlySet<string> ChangedDirectories { get; } =
        ChangedFiles.Select(Scheduler.DirectoryOf).Where(d => d.Length > 0).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// Orders a tier's tests so the likely failures run first and are reported first:
/// unknown tests (new, renamed, or in a changed file), then recent failures, then tests beside the change (in a
/// changed file's directory), then tests related to it, then known flakes, then the rest longest first. Within the
/// first five buckets a test is ranked by
/// its chance of failing per second it takes, so a quick test likely to fail runs before a slow one. The
/// order is a pure function of its inputs: the same history and change give the same order.
/// </summary>
public static class Scheduler
{
    /// <summary>The chance an unknown test fails: one with no history is as likely to fail as not.</summary>
    public const double UnknownChance = 0.5;

    /// <summary>A result this many places back counts this much less than the newest (a decay per result).</summary>
    public const double Decay = 0.7;

    /// <summary>A test whose newest results hold a failure within this many is a recent failure.</summary>
    public const int RecentWindow = 5;

    /// <summary>The seconds an unknown test is expected to take.</summary>
    public const double UnknownSeconds = 1;

    public static ImmutableArray<ScheduledTest> Order(string tier, IEnumerable<DriverTest> tests, TestHistory history, ScheduleContext context)
    {
        var scheduled = tests.Select(t => (Test: t, Record: history.Find(tier, t.Id)))
            .Select(t => Place(tier, t.Test, t.Record, context) with { Cores = t.Record?.Cores, MemMb = t.Record?.MemMb }).ToList();
        return
        [
            .. scheduled.Where(s => s.Bucket != Bucket.Rest)
                .OrderBy(s => s.Bucket)
                .ThenByDescending(s => s.Score)
                .ThenBy(s => s.Test.Id, StringComparer.Ordinal),
            .. scheduled.Where(s => s.Bucket == Bucket.Rest)
                .OrderByDescending(s => s.Seconds)
                .ThenBy(s => s.Test.Id, StringComparer.Ordinal),
        ];
    }

    /// <summary>The bucket <paramref name="test"/> falls in, its chance of failing and its expected seconds.</summary>
    public static ScheduledTest Place(string tier, DriverTest test, TestRecord? record, ScheduleContext context)
    {
        if (record is null || record.Recent.Length == 0)
            return new(test, Bucket.Unknown, UnknownChance, UnknownSeconds) { Known = false };
        var chance = FailChance(record.Recent);
        var seconds = Math.Max(record.MeanSeconds, ScheduledTest.MinSeconds);
        var file = test.File ?? record.File;
        if (file is not null && context.ChangedFiles.Contains(file))
            return new(test, Bucket.Unknown, Math.Max(chance, UnknownChance), seconds);
        var recentFail = record.Recent[^Math.Min(RecentWindow, record.Recent.Length)..].Any(c => c == 'F');
        if (recentFail && !record.IsFlake) return new(test, Bucket.RecentFailure, chance, seconds);
        if (file is not null && context.ChangedDirectories.Contains(DirectoryOf(file))) return new(test, Bucket.Near, chance, seconds);
        if (context.Related.Contains(test.Id)) return new(test, Bucket.Related, chance, seconds);
        if (record.IsFlake) return new(test, Bucket.Flake, chance, seconds);
        return new(test, Bucket.Rest, chance, seconds);
    }

    /// <summary>A repository-relative path's directory, '/'-separated; "" for a file at the root.</summary>
    public static string DirectoryOf(string file)
    {
        var path = file.Replace('\\', '/');
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    /// <summary>
    /// The chance a test fails next, from its results (newest last): each result weighs <see cref="Decay"/> times
    /// the one after it, a flake counts as a failure, and one pass and one failure of prior keep it off 0 and 1.
    /// </summary>
    public static double FailChance(string recent)
    {
        double fails = 0.1, total = 0.2, weight = 1;
        for (var i = recent.Length - 1; i >= 0; i--)
        {
            // A skip says nothing about failing, and does not age the results before it.
            if (recent[i] == 'S') continue;
            total += weight;
            if (recent[i] is 'F' or 'K') fails += weight;
            weight *= Decay;
        }
        return fails / total;
    }
}
