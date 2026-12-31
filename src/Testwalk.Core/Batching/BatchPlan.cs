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
/// bucket's tests start in the same batch. A driver's group (a .NET test class, a Go package) stays together: its
/// tests join the batch where the first of them falls in the order, because the tool runs a group at no extra
/// cost and a group split across batches pays the tool's start once per piece. Only a group the driver says
/// <see cref="DriverTest.Splits"/> is cut, once, when its slow tests take long enough to repay that start
/// (<see cref="WorthAStart"/>): its quick tests and its likeliest failures go ahead, and each part joins the batch
/// where its own first test falls, the slow part of a group that changed with the near tests at the latest. A test the history has not timed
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

    /// <summary>The longest a test may take, in seconds, and still go ahead of its group's slow ones.</summary>
    public const double Quick = 0.1;

    /// <summary>The seconds a group's slow tests must take together before the rest of the group goes ahead of them: the cut costs one more start of the tool.</summary>
    public const double WorthAStart = 5;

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
        var cut = CutGroups(order);
        string KeyOf(ScheduledTest test) =>
            test.Test.Group is not { } group ? "t:" + test.Test.Id : cut.Contains(group) && !GoesAhead(test) ? "s:" + group : "g:" + group;
        // Each unit's tests, in the order they appear: a group, a part of one that is cut, or a test with no group.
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
        void Place(string key, Bucket at)
        {
            if (!placed.Add(key)) return;
            var unit = groups[key];
            var unitSeconds = unit.Sum(t => t.Known ? t.Seconds : untimed);
            // The two parts of a cut group, one right after the other in a batch, would be one run of the tool again.
            var rejoins = current.Count > 0 && unit[0].Test.Group is { } group && current[^1].Test.Group == group;
            if (current.Count > 0 && (bucket != at || rejoins || sum + unitSeconds > seconds)) Flush();
            if (current.Count == 0) bucket = at;
            current.AddRange(unit);
            sum += unitSeconds;
            if (sum >= seconds) Flush();
        }
        // A group with a new test, one in a changed file or a recent failure is itself what changed: its slow tests count as near.
        var changed = order.Where(t => t.Bucket <= Bucket.RecentFailure && t.Test.Group is { } group && cut.Contains(group)).Select(t => "s:" + t.Test.Group).Distinct().ToArray();
        void PlaceChanged() => Array.ForEach(changed, key => Place(key, Bucket.Near));
        foreach (var test in order)
        {
            if (test.Bucket > Bucket.Near) PlaceChanged();
            Place(KeyOf(test), test.Bucket);
        }
        PlaceChanged();
        Flush();
        return batches.ToImmutable();
    }

    // The rest of the suite runs longest first, so a group with no test in an earlier bucket has nothing to gain.
    private static HashSet<string> CutGroups(ImmutableArray<ScheduledTest> order) =>
        [.. order.Where(t => t.Test.Group is not null).GroupBy(t => t.Test.Group!, StringComparer.Ordinal)
            .Where(g => g.All(t => t.Test.Splits) && g.First().Bucket != Bucket.Rest && g.Any(GoesAhead) && g.Where(t => !GoesAhead(t)).Sum(t => t.Seconds) >= WorthAStart)
            .Select(g => g.Key)];

    // A new test or a recent failure goes ahead whatever it takes: behind the cut it would pull all its group's slow tests to the front with it.
    private static bool GoesAhead(ScheduledTest test) => test.Bucket <= Bucket.RecentFailure || test.Seconds <= Quick;
}
