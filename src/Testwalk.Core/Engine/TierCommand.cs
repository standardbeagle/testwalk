using System.Collections.Immutable;

namespace Testwalk.Engine;

/// <summary>How a tier met the command line's selection: there was none, it got it, or it ran whole: it declares no select, or its runner has no filter for it.</summary>
public enum TierSelection { None, Selected, Whole }

/// <summary>
/// A tier's argv as it runs: its <c>run</c> with each placeholder replaced by its value, then, when
/// there is a selection and the tier declares <c>select</c>, its select arguments with
/// <c>{select}</c> standing for the items: with <c>select-join</c>, once, <c>{select}</c> the items
/// joined (a runner that reads one filter: <c>--filter A|B</c>); without it, once per item
/// (<c>{select}</c> alone gives each item as its own argument, for a runner that takes test files;
/// <c>--filter-method {select}</c> repeats the flag, for one that takes a flag per test).
/// </summary>
public static class TierCommand
{
    /// <summary>The same for <paramref name="selection"/>, which a tier with a <c>runner</c> gets as that runner's filters (<see cref="RunnerFilter"/>).</summary>
    public static (ImmutableArray<string> Argv, TierSelection Selection) Expand(
        TestTier tier, IReadOnlyDictionary<string, string> values, string repo, TestSelection selection)
    {
        if (tier.Runner is not { } runner || selection.IsEmpty) return Expand(tier, values, [.. selection.Items.Select(i => i.Text)]);
        var (run, _) = Expand(tier, values, []);
        var kept = RunnerFilter.Of(runner, repo, run, selection) ?? throw new InvalidOperationException($"tier '{tier.Name}' owns none of the selection, which ruled it out");
        return (kept, kept.SequenceEqual(run) ? TierSelection.Whole : TierSelection.Selected);
    }

    public static (ImmutableArray<string> Argv, TierSelection Selection) Expand(
        TestTier tier, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> selection)
    {
        var argv = ImmutableArray.CreateBuilder<string>();
        foreach (var arg in tier.Run.Argv) argv.Add(Replace(arg, values));
        if (selection.Count == 0) return (argv.ToImmutable(), TierSelection.None);
        if (!tier.DeclaresSelect) return (argv.ToImmutable(), TierSelection.Whole);
        IEnumerable<string> items = tier.SelectJoin is { } join ? [string.Join(join, selection)] : selection;
        foreach (var item in items)
        {
            var withItem = values.With("select", item);
            foreach (var arg in tier.Select) argv.Add(Replace(arg, withItem));
        }
        return (argv.ToImmutable(), TierSelection.Selected);
    }

    /// <summary>
    /// <paramref name="arg"/> with each placeholder replaced by its value: a tier's run and select,
    /// and the server's command and env. The file was read strictly, so every placeholder left here
    /// has a value; one without is a bug.
    /// </summary>
    public static string Replace(string arg, IReadOnlyDictionary<string, string> values) =>
        TestPlanFile.Placeholder().Replace(arg, m => values.TryGetValue(m.Groups[1].Value, out var value)
            ? value
            : throw new InvalidOperationException($"no value for the placeholder {m.Value}, which the file reader admitted"));

    private static Dictionary<string, string> With(this IReadOnlyDictionary<string, string> values, string name, string value) =>
        new(values) { [name] = value };
}
