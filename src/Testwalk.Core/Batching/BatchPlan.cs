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
/// counts as long (the target itself), so it never hides in a batch that is then far longer than planned; but where
/// many are untimed, as in a first run, together they count as <see cref="BatchesASlot"/> batches a slot, since a
/// batch for each would be mostly the tool's start.
/// A group longer than the target is a batch of its own.
/// </summary>
public static class BatchPlan
{
    /// <summary>The shortest batch duration a tier aims at unless it says otherwise (<c>batch-target</c>).</summary>
    public static readonly TimeSpan DefaultTarget = TimeSpan.FromSeconds(20);

    /// <summary>The batches a slot that a long tier, or its untimed tests, are cut into: enough that a slow one leaves the other slots work.</summary>
    public const int BatchesASlot = 4;

    /// <summary>
    /// What a tier's batches aim at when nothing says: <see cref="DefaultTarget"/>, or longer where the tests' known time would make more than
    /// <see cref="BatchesASlot"/> batches a slot. Each batch pays the tool's start again, seconds of CPU in a large project.
    /// </summary>
    public static TimeSpan TargetFor(ImmutableArray<ScheduledTest> order, int slots) =>
        TimeSpan.FromSeconds(Math.Max(DefaultTarget.TotalSeconds, order.Where(t => t.Known).Sum(t => t.Seconds) / (BatchesASlot * slots)));

    public static ImmutableArray<Batch> Cut(ImmutableArray<ScheduledTest> order, TimeSpan target, int slots)
    {
        var seconds = Math.Max(target.TotalSeconds, 0.001);
        var untimed = Math.Min(seconds, seconds * BatchesASlot * slots / Math.Max(1, order.Count(t => !t.Known)));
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
            var unitSeconds = unit.Sum(t => t.Known ? t.Seconds : untimed);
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
