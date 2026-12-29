using System.Collections.Immutable;
using Testwalk.Config;
using Testwalk.Git;
using Testwalk.Reports;
using Testwalk.Scheduling;

namespace Testwalk.Models;

/// <summary>
/// A project's list of the application models that had no driver when the rule came (<c>known-undriven "models/order.kdl"</c>
/// in the test file). It may only get shorter: each entry is held against the file as it was at the change's base commit
/// (<see cref="ChangeContext.BaseCommitAsync"/>), and one that was not on it there is refused. The first list takes only models the base
/// commit already has, and a project that has emptied its list cannot start another. A listed model git sees as renamed keeps its place.
/// </summary>
public sealed class KnownUndriven
{
    public const string Node = "known-undriven";

    /// <summary>The nodes at the start of a line, for git to look for in the file's history.</summary>
    private const string InHistory = "^[[:space:]]*" + Node + "[[:space:]]";

    private readonly ImmutableDictionary<string, string?> _entries;

    private KnownUndriven(ImmutableDictionary<string, string?> entries) => _entries = entries;

    public static KnownUndriven None { get; } = new(ImmutableDictionary<string, string?>.Empty);

    public bool Holds(string path) => _entries.ContainsKey(path);

    /// <summary>Why the entry may not stand; null when it may.</summary>
    public string? Refused(string path) => _entries.GetValueOrDefault(path);

    /// <summary>A model's path as every spelling of it is compared: relative to the test file's directory, with <c>/</c>.</summary>
    public static string Key(string model, string repo) =>
        Path.GetRelativePath(repo, Path.GetFullPath(model.Replace("{repo}", repo, StringComparison.Ordinal), Path.GetFullPath(repo))).Replace('\\', '/');

    /// <summary>
    /// The list <paramref name="entries"/> with each addition refused. Throws <see cref="CheckUnreadableException"/> when git cannot
    /// say what the list was: an addition nobody could see would pass.
    /// </summary>
    public static async Task<KnownUndriven> ReadAsync(string repo, ImmutableArray<string> entries, string? baseRef, CancellationToken ct)
    {
        if (entries.IsEmpty) return None;
        var listed = entries.Select(e => Key(e, repo)).ToArray();
        var commit = await ChangeContext.BaseCommitAsync(repo, baseRef, ct);
        var before = commit is null ? [] : await AtAsync(repo, commit, ct);
        var added = listed.Where(e => !before.Contains(e)).ToArray();
        string? refusal = null;
        IReadOnlySet<string> allowed = new HashSet<string>(StringComparer.Ordinal);
        if (added.Length > 0 && !before.IsEmpty)
        {
            allowed = await RenamedAsync(repo, commit!, [.. before.Except(listed)], ct);
            refusal = $"it was added to {Node}, which may only get shorter (compared with commit {commit![..Math.Min(10, commit!.Length)]})";
        }
        else if (added.Length > 0 && commit is not null && await EndedAsync(repo, commit, ct))
            refusal = $"it was added to {Node}, which this project had already emptied; the list may only get shorter";
        else if (added.Length > 0)
        {
            allowed = commit is null ? allowed : await FilesAsync(repo, commit, added, ct);
            refusal = $"it is new, and {Node} takes only models from before the list";
        }
        return new(listed.ToImmutableDictionary(e => e, e => before.Contains(e) || allowed.Contains(e) ? null : refusal, StringComparer.Ordinal));
    }

    /// <summary>The list as the commit has it, whichever of its names the test file had there.</summary>
    private static async Task<ImmutableHashSet<string>> AtAsync(string repo, string commit, CancellationToken ct)
    {
        foreach (var name in TestFiles)
        {
            if ((await FilesAsync(repo, commit, [name], ct)).Count == 0) continue;
            var text = await GitRunner.RunAsync(repo, ["show", $"{commit}:./{name}"], ct);
            try
            {
                return [.. Kdl.Parse(text).Where(n => n.Name == Node).SelectMany(n => n.Args.OfType<string>()).Select(e => Key(e, repo))];
            }
            catch (KdlSyntaxException e)
            {
                throw new CheckUnreadableException($"{Node} cannot be compared: {name} at {commit} does not read: {e.Message}");
            }
        }
        return [];
    }

    private static readonly string[] TestFiles = [ModuleMap.TestwalkFileName, ModuleMap.FileName];

    /// <summary>Which of the paths the commit has, relative to the test file's directory.</summary>
    private static async Task<IReadOnlySet<string>> FilesAsync(string repo, string commit, IEnumerable<string> paths, CancellationToken ct) =>
        Lines(await GitRunner.RunAsync(repo, ["ls-tree", "-r", "--name-only", commit, "--", .. paths], ct)).ToHashSet(StringComparer.Ordinal);

    private static async Task<bool> EndedAsync(string repo, string commit, CancellationToken ct) =>
        (await GitRunner.RunAsync(repo, ["log", "-1", "--format=%H", $"-G{InHistory}", commit, "--", .. TestFiles], ct)).Trim().Length > 0;

    private static async Task<IReadOnlySet<string>> RenamedAsync(string repo, string commit, ImmutableHashSet<string> gone, CancellationToken ct) =>
        Lines(await GitRunner.RunAsync(repo, ["diff", "-M", "--diff-filter=R", "--name-status", "--relative", commit, "--"], ct))
            .Select(l => l.Split('\t')).Where(l => l.Length == 3 && gone.Contains(l[1])).Select(l => l[2]).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Lines(string output) => output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
}
