using System.Collections.Immutable;

namespace Testwalk.Ranking;

/// <summary>What one run says of one test: it passed, it failed, or the run does not say (skipped, or not in its reports).</summary>
public enum Seen { Passed, Failed, Unknown }

/// <summary>One test in one run: what became of it, its seconds when the report gives them, and how many reports name it (two frameworks, two rows).</summary>
public sealed record SeenTest(Seen Outcome, double? Seconds, int Reports = 1);

/// <summary>A run of the tests with one fault in the product; <see cref="NotRun"/> says why it judges nothing, null when it does.</summary>
public sealed record FaultRun(string Fault, IReadOnlyDictionary<string, SeenTest> Tests, string? NotRun = null);

/// <summary>Where a test stands against a set of faults, the ones to keep first.</summary>
public enum Standing
{
    /// <summary>It catches a fault no other test catches, and the fault's run shows every other test.</summary>
    Alone,

    /// <summary>It catches faults that the tests ranked before it do not.</summary>
    Adds,

    /// <summary>The runs do not say enough: it did not pass without a fault, or a fault's run does not show it.</summary>
    NotJudged,

    /// <summary>Every fault it catches is caught by the tests ranked before it.</summary>
    Covered,

    /// <summary>It catches none of these faults.</summary>
    Nothing,
}

/// <summary>One test's place in the ranking: the faults it catches, those only it catches, and those it adds to the tests before it.</summary>
public sealed record RankedTest(string Name, Standing Standing, double? Seconds, ImmutableArray<string> Kills, ImmutableArray<string> Alone,
    ImmutableArray<string> Added, string? Why = null);

/// <summary>
/// Which test catches which fault. A test catches a fault when it passes in every run without one and fails in the run
/// with it. What a run does not show stays unknown: a test is never called covered, or without a kill, on a run that
/// left it out. Every answer is about these faults alone, so none of them is a reason to delete a test;
/// <see cref="HeldOut"/> measures how far the ranking carries to a fault it was not made with.
/// </summary>
public sealed class KillMatrix
{
    /// <summary>The seconds a test counts for when no report times it.</summary>
    private const double UntimedSeconds = 1;

    private const double LeastSeconds = 0.001;

    private readonly Dictionary<string, double?> _seconds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _leftOut = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _kills = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _unknown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _killers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _unseen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _notJudged = new(StringComparer.Ordinal);

    /// <summary>The faults whose runs judge the tests, by name.</summary>
    public ImmutableArray<string> Faults { get; }

    public KillMatrix(IReadOnlyList<IReadOnlyDictionary<string, SeenTest>> without, IEnumerable<FaultRun> with)
    {
        var reports = new Dictionary<string, int>(StringComparer.Ordinal);
        // A pass that fewer reports vouch for than without a fault leaves open what the lost report said.
        Seen Outcome(string name, SeenTest? seen) => seen is null || seen.Outcome == Seen.Passed && seen.Reports < reports[name] ? Seen.Unknown : seen.Outcome;

        foreach (var name in without.SelectMany(r => r.Keys).Distinct(StringComparer.Ordinal))
        {
            var seen = without.Select(r => r.GetValueOrDefault(name)).ToArray();
            reports[name] = seen.Max(s => s?.Reports ?? 0);
            var times = seen.Select(s => s?.Seconds).OfType<double>().ToArray();
            _seconds[name] = times.Length == 0 ? null : times.Average();
            var outcomes = seen.Select(s => Outcome(name, s)).ToArray();
            if (outcomes.All(o => o == Seen.Passed)) _kills[name] = new(StringComparer.Ordinal);
            else _leftOut[name] = outcomes.Contains(Seen.Passed) ? "passes in only some of the runs without a fault"
                : outcomes.Contains(Seen.Failed) ? "fails without a fault" : "did not run";
        }
        foreach (var name in _kills.Keys) _unknown[name] = new(StringComparer.Ordinal);
        var faults = ImmutableArray.CreateBuilder<string>();
        foreach (var run in with.OrderBy(f => f.Fault, StringComparer.Ordinal))
        {
            var seen = run.NotRun is null ? _kills.Keys.ToLookup(name => Outcome(name, run.Tests.GetValueOrDefault(name))) : null;
            if (seen is null || !seen.Contains(Seen.Passed) && !seen.Contains(Seen.Failed))
            {
                _notJudged[run.Fault] = run.NotRun ?? "its reports show no test that passes without a fault";
                continue;
            }
            faults.Add(run.Fault);
            _killers[run.Fault] = seen[Seen.Failed].ToHashSet(StringComparer.Ordinal);
            _unseen[run.Fault] = seen[Seen.Unknown].Count();
            foreach (var name in seen[Seen.Failed]) _kills[name].Add(run.Fault);
            foreach (var name in seen[Seen.Unknown]) _unknown[name].Add(run.Fault);
        }
        Faults = faults.ToImmutable();
    }

    /// <summary>How many tests pass in every run without a fault, so that a failure with one means something.</summary>
    public int Judged => _kills.Count;

    /// <summary>Why the run with <paramref name="fault"/> judges no test; null when it does.</summary>
    public string? WhyNotJudged(string fault) => _notJudged.GetValueOrDefault(fault);

    /// <summary>The tests that catch <paramref name="fault"/>, by name.</summary>
    public ImmutableArray<string> KillersOf(string fault) => [.. _killers[fault].Order(StringComparer.Ordinal)];

    /// <summary>How many of the <see cref="Judged"/> tests the run with <paramref name="fault"/> does not show: any of them might catch it.</summary>
    public int UnseenWith(string fault) => _unseen[fault];

    /// <summary>
    /// Every test, the ones to keep first: those that alone catch a fault (most such faults first), then whichever adds
    /// the most faults per second, until every fault that a test catches is caught. Then those the runs do not judge,
    /// those that add nothing, and those that catch nothing.
    /// </summary>
    public ImmutableArray<RankedTest> Rank()
    {
        var ranked = ImmutableArray.CreateBuilder<RankedTest>();
        ranked.AddRange(Take(null));
        var taken = ranked.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var rest = _kills.Keys.Where(n => !taken.Contains(n)).Select(name => _unknown[name].Count > 0
                ? Ranked(name, Standing.NotJudged) with { Why = $"not seen with {string.Join(", ", _unknown[name].Order(StringComparer.Ordinal))}" }
                : Ranked(name, _kills[name].Count > 0 ? Standing.Covered : Standing.Nothing))
            .Concat(_leftOut.Select(l => new RankedTest(l.Key, Standing.NotJudged, _seconds[l.Key], [], [], [], l.Value)));
        ranked.AddRange(rest.OrderBy(r => r.Standing).ThenByDescending(r => r.Kills.Length).ThenBy(r => r.Name, StringComparer.Ordinal));
        return ranked.ToImmutable();
    }

    // The tests that together catch every fault any test catches, in order, as if the fault 'without' were not known.
    private List<RankedTest> Take(string? without)
    {
        var taken = new List<RankedTest>();
        var open = _killers.Where(k => k.Key != without && k.Value.Count > 0).Select(k => k.Key).ToHashSet(StringComparer.Ordinal);
        var alone = open.Where(f => _killers[f].Count == 1 && _unseen[f] == 0).ToLookup(f => _killers[f].Single(), StringComparer.Ordinal);

        (double PerSecond, int Adds, string Name) Worth(string name)
        {
            var adds = _kills[name].Count(open.Contains);
            return (adds / Math.Max(LeastSeconds, _seconds[name] ?? UntimedSeconds), adds, name);
        }

        void Add(string name, Standing standing)
        {
            var added = _kills[name].Where(open.Contains).ToArray();
            open.ExceptWith(added);
            taken.Add(Ranked(name, standing, added, alone[name]));
        }

        foreach (var name in alone.Select(a => a.Key).OrderByDescending(n => alone[n].Count()).ThenBy(Worth, BestFirst).ToArray())
            Add(name, Standing.Alone);

        // What a test adds only ever shrinks, so the best of the queue is the best of all once its worth is up to date.
        var queue = new PriorityQueue<string, (double PerSecond, int Adds, string Name)>(open.SelectMany(f => _killers[f]).Distinct(StringComparer.Ordinal).Select(n => (n, Worth(n))), BestFirst);
        while (open.Count > 0)
        {
            queue.TryDequeue(out var name, out var was);
            var now = Worth(name!);
            if (now == was) Add(name!, Standing.Adds);
            else if (now.Adds > 0) queue.Enqueue(name!, now);
        }
        return taken;
    }

    private static readonly Comparer<(double PerSecond, int Adds, string Name)> BestFirst = Comparer<(double PerSecond, int Adds, string Name)>.Create((a, b) =>
        b.PerSecond.CompareTo(a.PerSecond) is var second and not 0 ? second
        : b.Adds.CompareTo(a.Adds) is var adds and not 0 ? adds
        : string.CompareOrdinal(a.Name, b.Name));

    private RankedTest Ranked(string name, Standing standing, IEnumerable<string>? added = null, IEnumerable<string>? alone = null) =>
        new(name, standing, _seconds[name], Sorted(_kills[name]), Sorted(alone), Sorted(added));

    private static ImmutableArray<string> Sorted(IEnumerable<string>? names) => names is null ? [] : [.. names.Order(StringComparer.Ordinal)];

    /// <summary>
    /// How far the ranking carries: each fault that a test catches is left out in turn and the tests are ranked with the
    /// others. It is held when a test taken for the other faults catches it too; unsure when only a test that stays
    /// because the other runs do not judge it does; lost when dropping the covered tests, and those without a kill,
    /// would have let it through.
    /// </summary>
    public (int Held, ImmutableArray<string> Unsure, ImmutableArray<string> Lost) HeldOut()
    {
        var held = 0;
        var unsure = ImmutableArray.CreateBuilder<string>();
        var lost = ImmutableArray.CreateBuilder<string>();
        foreach (var fault in Faults.Where(f => _killers[f].Count > 0))
        {
            // A killer of the fault was seen with it, so what it was not seen with is another fault.
            if (Take(fault).Any(t => _killers[fault].Contains(t.Name))) held++;
            else if (_killers[fault].Any(k => _unknown[k].Count > 0)) unsure.Add(fault);
            else lost.Add(fault);
        }
        return (held, unsure.ToImmutable(), lost.ToImmutable());
    }
}
