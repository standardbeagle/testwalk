using System.Collections.Immutable;
using Testwalk.Models;

namespace Testwalk.Engine;

/// <summary>
/// <c>testwalk fast</c>: the checks a change reaches, and only those, so a pre-commit hook can afford them. In a models
/// tier that is each static node (<see cref="ModelCheck.Fast"/>: statewalk check and tlc, kw check and verify, tlc)
/// beside whose model a file changed, or that the tier's <c>watch</c> globs reach. Any other tier runs
/// only when it says <c>fast #true</c>, whole, when its <c>watch</c> reaches the change (or always, with no
/// <c>watch</c>). A change to the test file itself reaches every fast check. No build runs.
/// </summary>
public static class FastMode
{
    /// <param name="root">The repository's root, which <paramref name="changed"/> is relative to.</param>
    /// <param name="workingDirectory">Where the test file is, which the models' paths are relative to.</param>
    /// <param name="changed">The changed files; null when the change is unknown or <c>--all</c> asked for every fast check.</param>
    public static ImmutableArray<TestTier> Select(ImmutableArray<TestTier> tiers, string root, string workingDirectory, ImmutableArray<string>? changed)
    {
        var files = changed?.Select(p => Path.GetFullPath(p, root)).ToImmutableArray();
        var everything = files is null || files.Value.Any(f => Path.GetDirectoryName(f) == Path.GetFullPath(workingDirectory)
            && Path.GetFileName(f) is Reports.ModuleMap.TestwalkFileName or TestPlan.FileName);
        bool Watched(TestTier tier) => files is { } fs && fs.Any(f =>
        {
            var relative = Path.GetRelativePath(workingDirectory, f).Replace('\\', '/');
            return !relative.StartsWith("../", StringComparison.Ordinal) && tier.Watch.Any(g => g.Matches(relative));
        });
        var selected = ImmutableArray.CreateBuilder<TestTier>();
        foreach (var tier in tiers)
        {
            if (!tier.Models.IsEmpty)
            {
                var watched = everything || Watched(tier);
                var nodes = tier.Models.Where(m => m.Fast && (watched || Reaches(m, workingDirectory, files!.Value))).ToImmutableArray();
                if (!nodes.IsEmpty) selected.Add(tier with { Models = nodes, Builds = [] });
            }
            else if (tier.Fast && (everything || tier.Watch.IsEmpty || Watched(tier)))
                selected.Add(tier);
        }
        return selected.ToImmutable();
    }

    /// <summary>A changed file beside the model: the model, its config, a module it extends. A driver below it is <c>run</c>'s.</summary>
    private static bool Reaches(ModelCheck check, string workingDirectory, ImmutableArray<string> files)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(check.Model, workingDirectory));
        return files.Any(f => Path.GetDirectoryName(f) == directory);
    }
}
