using System.Text.RegularExpressions;

namespace Testwalk.Git;

/// <summary>One whole-word occurrence <see cref="RepoTree.FindWordHitsAsync"/> found: the tracked file, its 1-based line and the word.</summary>
public sealed record WordHit(string Path, int Line, string Word);

/// <summary>
/// The repository's tracked files, read from git's index and never from a directory walk. A walk
/// is sized by whatever else is on disk (build trees, fetched corpora, nested worktrees, a symlink
/// back to the root) and has no bound; the index is sized by the repository and answers in
/// milliseconds. A claim about the repo is a claim about what is tracked: a file present only on
/// this disk is wrong for every other clone.
/// </summary>
public sealed class RepoTree
{
    private readonly SortedSet<string> _files;
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal);

    /// <summary>A tree over an explicit path list; <see cref="LoadAsync"/> builds one from the index.</summary>
    public RepoTree(string root, IEnumerable<string> trackedFiles)
    {
        Root = root;
        _files = new SortedSet<string>(
            trackedFiles.Where(p => p.Length > 0).Select(p => p.Replace('\\', '/')), StringComparer.Ordinal);
        foreach (var file in _files)
        {
            for (var slash = file.IndexOf('/'); slash > 0; slash = file.IndexOf('/', slash + 1))
                _directories.Add(file[..slash]);
        }
    }

    /// <summary>The directory the paths are relative to.</summary>
    public string Root { get; }

    /// <summary>Tracked paths relative to <see cref="Root"/>, '/'-separated, ordinal order.</summary>
    public IReadOnlyCollection<string> Files => _files;

    public static async Task<RepoTree> LoadAsync(string root, CancellationToken ct) =>
        new(root, (await GitRunner.RunAsync(root, ["ls-files", "-z"], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>True when <paramref name="path"/> is a tracked file or a directory holding one.</summary>
    public bool Contains(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        return _files.Contains(normalized) || _directories.Contains(normalized);
    }

    /// <summary>The first path segment of every tracked path under <paramref name="directory"/> (<c>""</c> for the root, or ending in <c>/</c>).</summary>
    public HashSet<string> EntriesUnder(string directory) =>
        _files.Where(f => f.StartsWith(directory, StringComparison.Ordinal)).Select(f => f[directory.Length..].Split('/', 2)[0]).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Expands declared doc roots against the tracked files: a literal file, a single-segment
    /// <c>*</c>/<c>?</c> glob, or a <c>dir/**</c> recursive root. A glob or recursive root yields
    /// only text docs (<c>.md</c>, <c>.mdx</c>, <c>.txt</c>); a literal root names its file exactly.
    /// </summary>
    public IReadOnlyList<string> ResolveDocFiles(IReadOnlyList<string> docRoots)
    {
        var docs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in docRoots)
        {
            var root = raw.Replace('\\', '/').Trim('/');
            if (root.Length == 0) continue;
            var recursive = root.IndexOf("**", StringComparison.Ordinal);
            if (recursive >= 0)
            {
                var prefix = root[..recursive].TrimEnd('/');
                docs.UnionWith(_files.Where(f => (prefix.Length == 0 || f.StartsWith(prefix + "/", StringComparison.Ordinal)) && IsTextDoc(f)));
            }
            else if (root.Contains('*') || root.Contains('?'))
            {
                var slash = root.LastIndexOf('/');
                var directory = slash < 0 ? "" : root[..slash];
                var segment = SegmentGlob(slash < 0 ? root : root[(slash + 1)..]);
                docs.UnionWith(_files.Where(f =>
                {
                    var at = f.LastIndexOf('/');
                    return (at < 0 ? "" : f[..at]) == directory && segment.IsMatch(f[(at + 1)..]) && IsTextDoc(f);
                }));
            }
            else if (_files.Contains(root))
            {
                docs.Add(root);
            }
        }
        return [.. docs];
    }

    /// <summary>
    /// Which of <paramref name="names"/> occur as whole words in a tracked file with one of
    /// <paramref name="extensions"/>: one <c>git grep -F -w -o</c> over the index, sized by the
    /// names asked about rather than by the tree.
    /// </summary>
    public async Task<HashSet<string>> FindWordsInSourceAsync(
        IReadOnlyCollection<string> names, IReadOnlyList<string> extensions, CancellationToken ct)
    {
        if (names.Count == 0 || extensions.Count == 0) return [];
        var args = new List<string> { "grep", "-F", "-w", "-o", "-h", "-I", "--no-color" };
        foreach (var name in names) args.AddRange(["-e", name]);
        args.Add("--");
        args.AddRange(extensions.Select(e => "*" + e));
        // Exit 1 is "nothing matched": an answer.
        var output = await GitRunner.RunAsync(Root, args, [0, 1], ct);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Every place one of <paramref name="names"/> occurs as a whole word in a tracked text file:
    /// its path, its 1-based line and the name found. One <c>git grep -F -w -n -o</c> over the
    /// index, sized by the names asked about rather than by the tree.
    /// </summary>
    public async Task<IReadOnlyList<WordHit>> FindWordHitsAsync(IReadOnlyCollection<string> names, CancellationToken ct)
    {
        if (names.Count == 0) return [];
        var args = new List<string> { "grep", "-F", "-w", "-n", "-o", "-I", "-z", "--no-color" };
        foreach (var name in names) args.AddRange(["-e", name]);
        // Exit 1 is "nothing matched": an answer.
        var output = await GitRunner.RunAsync(Root, args, [0, 1], ct);
        var hits = new List<WordHit>();
        foreach (var record in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // -z writes path NUL line NUL match.
            var parts = record.Split('\0');
            if (parts.Length == 3 && int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var line))
                hits.Add(new WordHit(parts[0], line, parts[2]));
        }
        return hits;
    }

    private static bool IsTextDoc(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".md" or ".txt" or ".mdx";

    private static Regex SegmentGlob(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.CultureInvariant);
}
