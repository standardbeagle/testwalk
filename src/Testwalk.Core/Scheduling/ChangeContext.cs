using System.Collections.Immutable;
using System.Globalization;
using Testwalk.Git;
using Testwalk.Reports;

namespace Testwalk.Scheduling;

/// <summary>
/// A change: its <see cref="Files"/>, relative to the repository's root, as drivers and the module map name them, and
/// why there may be more of them than git could say (<see cref="Untold"/>; null when these are all).
/// <see cref="Prefix"/> is the test file's directory under that root, <c>""</c> or ending in <c>/</c>.
/// </summary>
public sealed record Change(ImmutableArray<string> Files, string Prefix, string? Untold)
{
    /// <summary>The changed files under the test file's directory, relative to it, as a tier's <c>watch</c> names them.</summary>
    public IEnumerable<string> Local => Files.Where(f => f.StartsWith(Prefix, StringComparison.Ordinal)).Select(f => f[Prefix.Length..]);
}

/// <summary>
/// The files a change touches, from git: what differs between <c>base</c> and the working tree (committed and
/// not), plus untracked files git does not ignore. The base is the one given, else the merge base with the
/// remote's default branch, else HEAD (only uncommitted work). Outside git, or when git cannot answer, the change
/// is empty and says why it is not told: scheduling then rests on history alone.
/// </summary>
public static class ChangeContext
{
    public static async Task<Change> ChangeAsync(string repo, string? baseRef, CancellationToken ct)
    {
        try
        {
            var prefix = (await GitRunner.RunAsync(repo, ["rev-parse", "--show-prefix"], ct)).Trim();
            var from = baseRef ?? await RemoteBaseAsync(repo, ct);
            // With a remote, what is committed here may be part of the change, and HEAD alone does not show it.
            var untold = from is null && (await GitRunner.RunAsync(repo, ["remote"], ct)).Trim().Length > 0
                ? "there is no merge base with the remote's default branch (a shallow clone, or none of origin/HEAD, origin/main and origin/master)"
                : null;
            from ??= "HEAD";
            var diff = await GitRunner.RunAsync(repo, ["diff", "--name-only", "--no-renames", "--no-relative", from, "--"], ct);
            var untracked = await GitRunner.RunAsync(repo, ["ls-files", "--others", "--exclude-standard", "--full-name", "--", ":/"], ct);
            // Both from the repository's root, and all of it, wherever in it the test file is.
            return new([.. $"{diff}\n{untracked}".Split('\n').Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], prefix, untold);
        }
        catch (CheckUnreadableException e)
        {
            return new([], "", e.Message);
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

    /// <summary>
    /// The commit that is checked out, and whether the tree differs from it (an untracked file git does not ignore is a difference);
    /// nulls outside git and before the first commit.
    /// </summary>
    public static async Task<(string? Commit, bool? Dirty)> CheckedOutAsync(string repo, CancellationToken ct)
    {
        try
        {
            // Its headers start with '#', and an entry never does.
            const string head = "# branch.oid ";
            var status = (await GitRunner.RunAsync(repo, ["--no-optional-locks", "status", "--porcelain=v2", "--branch", "--untracked-files=normal"], ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var commit = status.First(l => l.StartsWith(head, StringComparison.Ordinal))[head.Length..].Trim();
            return commit == "(initial)" ? (null, null) : (commit, status.Any(l => l[0] != '#'));
        }
        catch (CheckUnreadableException)
        {
            return (null, null);
        }
    }

    /// <summary>The commit <paramref name="reference"/> names, and when it was committed; null when it names none.</summary>
    public static async Task<(string Commit, DateTimeOffset At)?> CommitOfAsync(string repo, string reference, CancellationToken ct)
    {
        if (reference.StartsWith('-')) return null;
        try
        {
            var said = await GitRunner.RunAsync(repo, ["show", "-s", "--no-show-signature", "--format=%H %cI", $"{reference}^{{commit}}", "--"], ct);
            return said.Trim().Split(' ') is [var commit, var at] ? (commit, DateTimeOffset.Parse(at, CultureInfo.InvariantCulture)) : null;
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

    /// <summary>
    /// The commit a change is judged against: the merge base with <paramref name="baseRef"/>, else with the remote's default branch,
    /// else HEAD in a repository with no remote (only uncommitted work is then a change). Null before the first commit. Throws
    /// <see cref="CheckUnreadableException"/> where git cannot tell, a shallow clone without the default branch among them.
    /// </summary>
    public static async Task<string?> BaseCommitAsync(string repo, string? baseRef, CancellationToken ct)
    {
        if (baseRef is not null)
        {
            try
            {
                return (await GitRunner.RunAsync(repo, ["merge-base", "HEAD", baseRef], ct)).Trim();
            }
            catch (CheckUnreadableException)
            {
                return (await GitRunner.RunAsync(repo, ["rev-parse", "--verify", $"{baseRef}^{{commit}}"], ct)).Trim();
            }
        }
        // Outside git this throws, before anything takes a missing answer for a repository without a remote.
        var shallow = (await GitRunner.RunAsync(repo, ["rev-parse", "--is-shallow-repository"], ct)).Trim() == "true";
        if (await RemoteBaseAsync(repo, ct) is { } remote) return remote;
        if (shallow)
            throw new CheckUnreadableException("this clone is shallow and has no merge base with the remote's default branch; "
                + "fetch the whole history (actions/checkout: `fetch-depth: 0`) or name the commit with --base");
        var head = (await GitRunner.RunAsync(repo, ["rev-parse", "--verify", "--quiet", "HEAD"], [0, 1], ct)).Trim();
        return head.Length == 0 ? null : head;
    }

    private static async Task<string?> RemoteBaseAsync(string repo, CancellationToken ct)
    {
        // 1: no common commit; 128: no such branch. A repository without a remote answers 128 to each.
        var bases = await Task.WhenAll(new[] { "origin/HEAD", "origin/main", "origin/master" }
            .Select(branch => GitRunner.RunAsync(repo, ["merge-base", "HEAD", branch], [0, 1, 128], ct)));
        return bases.Select(b => b.Trim()).FirstOrDefault(b => b.Length > 0);
    }
}
