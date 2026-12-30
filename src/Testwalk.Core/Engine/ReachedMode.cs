using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Testwalk.Models;
using Testwalk.Reports;
using Testwalk.Scheduling;

namespace Testwalk.Engine;

/// <summary>
/// <c>testwalk --reached</c>: a run, with its builds and services, of what a change reaches, and no more. The change
/// reaches the modules its files belong to and those that use them (<see cref="ModuleMap.ReachedBy"/>). A driver tier runs its
/// tests in the buckets up to <see cref="Bucket.Related"/> (<see cref="Drivers.DriverTier"/>), a models tier the nodes of the
/// reached modules' <c>models</c>, any other tier runs whole, unless it has a <c>watch</c> that the change does not match. A
/// changed file in no module, the test file, or a change git cannot tell, reaches everything.
/// </summary>
public static class ReachedMode
{
    /// <param name="plan">The test file.</param>
    /// <param name="tiers">The tiers a run without <c>--reached</c> would run.</param>
    /// <param name="change">What changed.</param>
    /// <param name="repo">Where the test file is, which the models' paths are relative to.</param>
    /// <param name="baseRef">The <c>--base</c> the change was asked for with, if any.</param>
    public static (ImmutableArray<TestTier> Tiers, Reach Reach) Select(TestPlan plan, ImmutableArray<TestTier> tiers, Change change, string repo, string? baseRef)
    {
        var modules = plan.Modules.ReachedBy(change.Files);
        var everything = Everything(plan.Modules, change);
        var selected = ImmutableArray.CreateBuilder<TestTier>();
        var notRun = ImmutableArray.CreateBuilder<TierNotRun>();
        foreach (var tier in plan.Tiers)
        {
            if (tiers.All(t => t.Name != tier.Name))
                notRun.Add(TierNotRun.NotNamed(tier));
            else if (everything is not null || tier.Driver is not null || tier.Watches(change.Local))
                selected.Add(tier);
            else if (tier.Models.IsEmpty)
            {
                if (tier.Watch.IsEmpty) selected.Add(tier);
                else notRun.Add(new(tier.Name, "the change matches none of its `watch` globs", 0));
            }
            else
            {
                var reached = tier.Models.Where(m => FromRoot(m.Model, repo, change.Prefix) is var path
                    && modules.Any(module => module.Models.Any(g => g.Matches(path)))).ToArray();
                if (reached.Length == 0)
                    notRun.Add(new(tier.Name, $"the change reaches none of its models ({ModelsIn(tier)})", ModelsIn(tier)));
                else
                {
                    // As a selection picks them: with the gen node whose scenarios a run node reads.
                    var picked = ModelsTier.Picked(tier.Models, [.. reached.Select(m => m.Id)]);
                    selected.Add(tier with { Models = [.. tier.Models.Where(picked.Contains)] });
                }
            }
        }
        return (selected.ToImmutable(), new Reach([.. modules.Select(m => m.Name)], everything, notRun.ToImmutable(), baseRef));
    }

    /// <summary>How many models the tier's nodes are about.</summary>
    public static int ModelsIn(TestTier tier) => tier.Models.Select(m => m.Model).Distinct(StringComparer.Ordinal).Count();

    /// <summary>Why the change reaches everything; null when the modules say what it reaches.</summary>
    private static string? Everything(ModuleMap map, Change change)
    {
        if (change.Untold is { } why) return $"what changed cannot be told: {why}";
        if (change.Files.FirstOrDefault(f => f == change.Prefix + ModuleMap.TestwalkFileName || f == change.Prefix + ModuleMap.FileName) is { } plan)
            return $"{plan} is the test file";
        var shared = change.Files.Where(f => map.Holding(f).IsEmpty).ToArray();
        return shared.Length == 0 ? null
            : $"{shared[0]} belongs to no module" + (shared.Length > 1 ? $", and {shared.Length - 1} more" : "") + (map.IsEmpty ? " (the test file declares none)" : "");
    }

    /// <summary>A model's path from the repository's root, as the module map names it.</summary>
    private static string FromRoot(string model, string repo, string prefix)
    {
        var here = Path.GetFullPath(repo);
        var root = Path.GetFullPath(string.Concat(prefix.Where(c => c == '/').Select(_ => "../")) + ".", here);
        return Path.GetRelativePath(root, Path.GetFullPath(KnownUndriven.Key(model, here), here)).Replace('\\', '/');
    }
}

/// <summary>What a <c>--reached</c> run left out of a tier that ran: so many of its tests, or of its models.</summary>
public sealed record LeftOut(int Count, bool Models)
{
    public override string ToString() => $"{Count} {(Models ? "model" : "test")}{(Count == 1 ? "" : "s")}";
}

/// <summary>A tier a run did not run, why, and how many models it has.</summary>
public sealed record TierNotRun(string Tier, string Why, int Models)
{
    public static TierNotRun Of(TestTier tier, string why) => new(tier.Name, why, ReachedMode.ModelsIn(tier));

    public static TierNotRun NotNamed(TestTier tier) => Of(tier, tier.NamedOnly ? "named-only, and not named with --tier" : "not named with --tier");
}

/// <summary>
/// What a <c>--reached</c> run is kept to: the reached <see cref="Modules"/>, unless something reaches
/// <see cref="Everything"/> (then what does), the tiers that do not run, and the <c>--base</c> it was given.
/// </summary>
public sealed record Reach(ImmutableArray<string> Modules, string? Everything, ImmutableArray<TierNotRun> NotRun, string? Base)
{
    private const string FullRun = "run testwalk without --reached before a merge";

    /// <summary>The options that ask for this run again.</summary>
    public ImmutableArray<string> Argv => Base is null ? ["--reached"] : ["--reached", "--base", Base];

    public int TestsLeftOut(IEnumerable<TierVerdict> tiers) => tiers.Sum(t => t.LeftOut is { Models: false } left ? left.Count : 0);

    public int ModelsLeftOut(IEnumerable<TierVerdict> tiers) => tiers.Sum(t => t.LeftOut is { Models: true } left ? left.Count : 0) + NotRun.Sum(t => t.Models);

    /// <summary>What the run is about to do, for a change of <paramref name="files"/> files.</summary>
    public string Said(int files) => Everything is not null ? $"everything runs: {Everything}"
        : $"the change ({files} files) reaches {(Modules.IsEmpty ? "no module" : string.Join(", ", Modules))}";

    /// <summary>What the run's last line says of it.</summary>
    public string Line(IReadOnlyCollection<TierVerdict> tiers) => Everything is not null ? $"reached: everything ({Everything})"
        : $"reached only: {new LeftOut(TestsLeftOut(tiers), false)} and {new LeftOut(ModelsLeftOut(tiers), true)} left out";

    /// <summary>What a pass carries, so that it never reads as the full run's.</summary>
    public IEnumerable<Finding> Disclose(IEnumerable<TierVerdict> tiers)
    {
        if (Everything is not null)
            yield return new Finding("reached", $"no test of the tiers that ran was left out: {Everything}",
                "put the file in a module's `paths`, or name the commit the change starts from with --base");
        foreach (var tier in tiers.Where(t => t.LeftOut is { Count: > 0 }))
            yield return new Finding(tier.Tier.Name, $"{tier.Measure.Ran} tests ran; {tier.LeftOut} left out, which the change does not reach", FullRun);
        foreach (var tier in NotRun) yield return new Finding(tier.Tier, $"not run: {tier.Why}", FullRun);
    }

    /// <summary>The result line's <c>reached</c>, beside the counts.</summary>
    public JsonObject Json()
    {
        var reached = new JsonObject { ["modules"] = new JsonArray([.. Modules.Select(m => (JsonNode)m)]) };
        if (Everything is not null) reached["everything"] = Everything;
        return reached;
    }
}
