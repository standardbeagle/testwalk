using System.Collections.Immutable;
using Testwalk.Scheduling;

namespace Testwalk.Batching;

/// <summary>One batch of a driver tier: the tests one <c>run</c> request runs, their bucket, and the seconds the history expects them to take.</summary>
public sealed record Batch(int Index, Bucket Bucket, ImmutableArray<ScheduledTest> Tests, double Seconds)
{
    public ImmutableArray<string> Ids => [.. Tests.Select(t => t.Test.Id)];
}

/// <summary>
/// Cuts a tier's failure-first order into batches of about a target duration, from the seconds the history
/// gives each test. The order is kept: batches are cut from it front to back, so the first batch holds the
/// likeliest failures. A bucket boundary ends a batch, so an early bucket's results are reported before a later
/// bucket's tests start in the same batch. A driver's group (a .NET test class, a Go package) is never split: its
/// tests join the batch where the first of them falls in the order, because the tool runs a group at no extra
/// cost and a group split across batches pays the tool's start once per piece. A test the history has not timed
/// counts as long (the target itself), so it never hides in a batch that is then far longer than planned.
/// A group longer than the target is a batch of its own.
/// </summary>
public static class BatchPlan
{
    /// <summary>The batch duration a tier aims at unless it says otherwise (<c>batch-target</c>).</summary>
    public static readonly TimeSpan DefaultTarget = TimeSpan.FromSeconds(20);

    /// <summary>The seconds <paramref name="test"/> is expected to take in a batch aiming at <paramref name="target"/> seconds.</summary>
    public static double Expected(ScheduledTest test, double target) => test.Known ? test.Seconds : target;

    public static ImmutableArray<Batch> Cut(ImmutableArray<ScheduledTest> order, TimeSpan target)
    {
        var seconds = Math.Max(target.TotalSeconds, 0.001);
        // Each group's tests, in the order they appear; a test with no group is its own.
        var groups = new Dictionary<string, List<ScheduledTest>>(StringComparer.Ordinal);
        foreach (var test in order)
        {
            var key = KeyOf(test);
            if (!groups.TryGetValue(key, out var members)) groups[key] = members = [];
            members.Add(test);
        }
        var batches = ImmutableArray.CreateBuilder<Batch>();
        var current = new List<ScheduledTest>();
        var bucket = Bucket.Unknown;
        double sum = 0;
        void Flush()
        {
            if (current.Count == 0) return;
            batches.Add(new Batch(batches.Count, bucket, [.. current], sum));
            current = [];
            sum = 0;
        }
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var test in order)
        {
            var key = KeyOf(test);
            if (!placed.Add(key)) continue;
            var unit = groups[key];
            var unitSeconds = unit.Sum(t => Expected(t, seconds));
            if (current.Count > 0 && (bucket != test.Bucket || sum + unitSeconds > seconds)) Flush();
            if (current.Count == 0) bucket = test.Bucket;
            current.AddRange(unit);
            sum += unitSeconds;
            if (sum >= seconds) Flush();
        }
        Flush();
        return batches.ToImmutable();
    }

    private static string KeyOf(ScheduledTest test) => test.Test.Group is { } group ? "g:" + group : "t:" + test.Test.Id;
}
