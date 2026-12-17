using System.Text.RegularExpressions;

namespace Testwalk.Reports;

/// <summary>
/// Which C# namespaces use which, read from the source text: a file in namespace <c>A</c> that
/// names <c>B</c> (a <c>using</c>, an alias, a qualified name, even a comment) uses <c>B</c>, and
/// every namespace uses its enclosing ones, whose types it sees unqualified. A qualified name
/// counts for the longest declared namespace it starts with, so <c>X.Host.Config.Loader</c> uses
/// <c>X.Host.Config</c> and not <c>X.Host</c>. Reading more than the compiler would (comments,
/// strings) only selects more tests, never fewer; what it cannot see is a project-wide global
/// using, which the architecture tests ban for the solution's own namespaces.
/// </summary>
public sealed partial class NamespaceGraph
{
    private readonly Dictionary<string, HashSet<string>> _declaredIn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _files = new(StringComparer.Ordinal);

    private NamespaceGraph() { }

    /// <summary>Every declared namespace.</summary>
    public IEnumerable<string> Namespaces => _files.Keys;

    /// <summary>The files that declare <paramref name="ns"/>.</summary>
    public IReadOnlySet<string> FilesOf(string ns) => _files.TryGetValue(ns, out var files) ? files : new HashSet<string>();

    /// <summary>The graph of <paramref name="code"/>: repository paths with their text.</summary>
    public static NamespaceGraph Read(IEnumerable<(string Path, string Text)> code)
    {
        var graph = new NamespaceGraph();
        var files = code.Select(f => (f.Path, f.Text, Declared: Declaration().Matches(f.Text).Select(m => m.Groups["ns"].Value).ToHashSet(StringComparer.Ordinal))).ToList();
        foreach (var (path, _, declared) in files)
        {
            foreach (var ns in declared)
            {
                Add(graph._declaredIn, Directory(path), ns);
                Add(graph._files, ns, path);
            }
        }
        foreach (var (_, text, declared) in files)
        {
            foreach (var user in declared)
            {
                foreach (var used in Enclosing(user).Where(graph._files.ContainsKey)) Add(graph._users, used, user);
                foreach (Match name in DottedName().Matches(text))
                {
                    if (graph.LongestDeclaredPrefix(name.Value) is { } used && used != user) Add(graph._users, used, user);
                }
            }
        }
        return graph;
    }

    /// <summary>
    /// The namespaces a change to <paramref name="path"/> is a change to: those declared in its
    /// directory; else those of the nearest enclosing directory that declares any (an embedded
    /// resource beside its code); else every one declared under its directory (a project's root,
    /// whose entry point declares none). Empty when no code is near it.
    /// </summary>
    public IReadOnlySet<string> Owning(string path)
    {
        var directory = Directory(path);
        for (var at = directory; ; at = Directory(at))
        {
            if (_declaredIn.TryGetValue(at, out var declared)) return declared;
            if (at.Length == 0) break;
        }
        var prefix = directory.Length == 0 ? "" : directory + "/";
        return _declaredIn.Where(d => d.Key.StartsWith(prefix, StringComparison.Ordinal)).SelectMany(d => d.Value).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The test namespaces nearest to <paramref name="namespaces"/>: for each, the test namespaces
    /// that use it (and itself, when it is one); for one that no test namespace uses, the same
    /// asked of the namespaces that use it, layer by layer, until tests are found or no user is
    /// left. These are the tests that exercise a change most directly; the ones further out are
    /// left to the full run at the landing, since in code this coupled the whole closure is nearly
    /// every test.
    /// </summary>
    public IReadOnlySet<string> NearestTests(IEnumerable<string> namespaces, Func<string, bool> isTest)
    {
        var tests = new HashSet<string>(StringComparer.Ordinal);
        var reached = new HashSet<string>(namespaces, StringComparer.Ordinal);
        for (var layer = reached.ToList(); layer.Count > 0; )
        {
            var next = new List<string>();
            foreach (var ns in layer)
            {
                IEnumerable<string> users = _users.TryGetValue(ns, out var found) ? found : [];
                var near = users.Where(isTest).ToList();
                if (isTest(ns)) near.Add(ns);
                if (near.Count > 0) tests.UnionWith(near);
                else next.AddRange(users.Where(user => reached.Add(user)));
            }
            layer = next;
        }
        return tests;
    }

    private string? LongestDeclaredPrefix(string name)
    {
        for (var candidate = name; ; )
        {
            if (_files.ContainsKey(candidate)) return candidate;
            var dot = candidate.LastIndexOf('.');
            if (dot < 0) return null;
            candidate = candidate[..dot];
        }
    }

    private static IEnumerable<string> Enclosing(string ns)
    {
        for (var dot = ns.LastIndexOf('.'); dot > 0; dot = ns.LastIndexOf('.', dot - 1)) yield return ns[..dot];
    }

    private static string Directory(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private static void Add(Dictionary<string, HashSet<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var set)) map[key] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(value);
    }

    // `namespace A.B;` or `namespace A.B {`, at the start of a line.
    [GeneratedRegex(@"^\s*namespace\s+(?<ns>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)\s*[;{]?", RegexOptions.Multiline)]
    private static partial Regex Declaration();

    [GeneratedRegex(@"(?<![A-Za-z0-9_.])[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*")]
    private static partial Regex DottedName();
}
