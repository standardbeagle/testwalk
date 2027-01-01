using System.Collections.Immutable;
using Testwalk.Config;

namespace Testwalk.Batching;

/// <summary>
/// What a tier's file says of its groups, by globs over their names (<c>alone "**/daemon"</c>, <c>side-by-side "**/parser"</c>):
/// which need the machine to themselves, and of which two parts may run at once.
/// </summary>
public sealed record GroupMarks(ImmutableArray<PathGlob> Alone, ImmutableArray<PathGlob> SideBySide)
{
    public static GroupMarks None { get; } = new([], []);

    public bool RunsAlone(string group) => Alone.Any(g => g.Matches(group));

    public bool RunsSideBySide(string group) => SideBySide.Any(g => g.Matches(group));

    /// <summary>The globs that match none of <paramref name="groups"/>: a mark that protects nothing, most often a misspelt one.</summary>
    public ImmutableArray<string> Unmatched(IReadOnlyCollection<string> groups) =>
        [.. Alone.Concat(SideBySide).Where(g => !groups.Any(g.Matches)).Select(g => g.Pattern)];
}
