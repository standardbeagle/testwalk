using System.Collections.Immutable;
using Testwalk.Git;
using Testwalk.Reports;

namespace Testwalk.Scheduling;

/// <summary>
/// The files a change touches, from git: what differs between <c>base</c> and the working tree (committed and
/// not), plus untracked files git does not ignore. The base is the one given, else the merge base with the
/// remote's default branch, else HEAD (only uncommitted work). Outside git, or when git cannot answer, the change
/// is unknown and empty: scheduling then rests on history alone.
/// </summary>
public static class ChangeContext
{
    public static async Task<ImmutableArray<string>> ChangedFilesAsync(string repo, string? baseRef, CancellationToken ct)
    {
        try
        {
            var root = (await GitRunner.RunAsync(repo, ["rev-parse", "--show-toplevel"], ct)).Trim();
            var from = baseRef ?? await DefaultBaseAsync(repo, ct);
            var diff = await GitRunner.RunAsync(repo, ["diff", "--name-only", "--no-renames", from, "--"], ct);
            var untracked = await GitRunner.RunAsync(repo, ["ls-files", "--others", "--exclude-standard"], ct);
            // Paths relative to the repository's root, as drivers and the module map name them.
            var prefix = Path.GetRelativePath(root, repo).Replace('\\', '/');
            IEnumerable<string> fromRoot = diff.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            IEnumerable<string> local = untracked.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => prefix == "." ? p : $"{prefix}/{p}");
            return [.. fromRoot.Concat(local).Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }
        catch (CheckUnreadableException)
        {
            return [];
        }
    }

    /// <summary>The files staged for the next commit, relative to the repository's root: what a pre-commit hook judges. Null outside git.</summary>
    public static async Task<ImmutableArray<string>?> StagedFilesAsync(string repo, CancellationToken ct)
    {
        try
        {
            var staged = await GitRunner.RunAsync(repo, ["diff", "--cached", "--name-only", "--no-renames", "--"], ct);
            return [.. staged.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => p.Length > 0).Order(StringComparer.Ordinal)];
        }
        catch (CheckUnreadableException)
        {
            return null;
        }
    }

    /// <summary>The repository's root, or null outside git.</summary>
    public static async Task<string?> RootAsync(string repo, CancellationToken ct)
    {
        try
        {
            return (await GitRunner.RunAsync(repo, ["rev-parse", "--show-toplevel"], ct)).Trim();
        }
        catch (CheckUnreadableException)
        {
            return null;
        }
    }

    /// <summary>The identity history is kept under: the repository's first root commit, else its path.</summary>
    public static async Task<string> RepositoryKeyAsync(string repo, CancellationToken ct)
    {
        try
        {
            var roots = (await GitRunner.RunAsync(repo, ["rev-list", "--max-parents=0", "HEAD"], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (roots.Length > 0) return roots.Order(StringComparer.Ordinal).First();
        }
        catch (CheckUnreadableException)
        {
        }
        return Path.GetFullPath(repo);
    }

    private static async Task<string> DefaultBaseAsync(string repo, CancellationToken ct)
    {
        foreach (var candidate in new[] { "origin/HEAD", "origin/main", "origin/master" })
        {
            try
            {
                return (await GitRunner.RunAsync(repo, ["merge-base", "HEAD", candidate], ct)).Trim();
            }
            catch (CheckUnreadableException)
            {
            }
        }
        return "HEAD";
    }
}
