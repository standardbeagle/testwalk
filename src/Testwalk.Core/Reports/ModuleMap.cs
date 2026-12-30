using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Testwalk.Config;

namespace Testwalk.Reports;

/// <summary>
/// One module of a project's map: the tracked code it owns (<see cref="Paths"/>), the literal
/// strings other code refers to it by (<see cref="Names"/>: a namespace, an import path), its tests
/// by file (<see cref="Tests"/>), the modules it may refer to (<see cref="Uses"/>), each a
/// declared edge, and the lifecycle model files whose behaviour it implements (<see cref="Models"/>),
/// which the lifecycle check drives when a change reaches the module. <see cref="Line"/> is where it
/// is declared, for messages.
/// </summary>
public sealed record Module(string Name, int Line, ImmutableArray<PathGlob> Paths, ImmutableArray<string> Names,
    ImmutableArray<PathGlob> Tests, ImmutableArray<string> Uses, ImmutableArray<PathGlob> Models)
{
    /// <summary>Whether the module owns <paramref name="path"/> by its paths.</summary>
    public bool Owns(string path) => Paths.Any(g => g.Matches(path));
}

/// <summary>
/// A project's modules, as <c>worktrack-test.kdl</c>'s <c>module</c> nodes declare them, read
/// strictly (<see cref="Read"/>): an unknown node, a missing argument, a glob that does not parse,
/// a <c>uses</c> naming an undeclared module (or the module itself) and a name declared twice are
/// each refused with their line. Core names no language: <see cref="Module.Names"/> are literal
/// strings, looked for as whole words. A path is owned by the first module, in file order, whose
/// paths match it; a path no module owns is shared.
/// </summary>
public sealed partial class ModuleMap
{
    /// <summary>The project's file the map is read from, at the repository's root.</summary>
    public const string FileName = "worktrack-test.kdl";

    /// <summary>The name a repository outside worktrack gives the file; read in preference to <see cref="FileName"/>.</summary>
    public const string TestwalkFileName = "testwalk.kdl";

    /// <summary>The plan file in <paramref name="repo"/>: <c>testwalk.kdl</c> when there is one, else <c>worktrack-test.kdl</c>.</summary>
    public static string PathIn(string repo) =>
        File.Exists(Path.Combine(repo, TestwalkFileName)) ? Path.Combine(repo, TestwalkFileName) : Path.Combine(repo, FileName);

    /// <summary>The top-level node a module is declared with.</summary>
    public const string NodeName = "module";

    private static readonly string[] ModuleNodes = ["paths", "names", "tests", "uses", "models"];

    public static ModuleMap Empty { get; } = new([]);

    public ModuleMap(ImmutableArray<Module> modules) => Modules = modules;

    /// <summary>The modules in file order.</summary>
    public ImmutableArray<Module> Modules { get; }

    public bool IsEmpty => Modules.IsEmpty;

    /// <summary>The module owning <paramref name="path"/>, or null when it is shared.</summary>
    public Module? Owner(string path) => Modules.FirstOrDefault(m => m.Owns(path));

    /// <summary>
    /// The modules <paramref name="path"/> belongs to: the one owning it, and each whose <c>tests</c> or <c>models</c> name it.
    /// Empty when it is shared.
    /// </summary>
    public ImmutableArray<Module> Holding(string path)
    {
        var owner = Owner(path);
        return [.. Modules.Where(m => ReferenceEquals(m, owner) || m.Tests.Any(g => g.Matches(path)) || m.Models.Any(g => g.Matches(path)))];
    }

    /// <summary>The modules a change to <paramref name="files"/> reaches: those the files belong to, and every module that uses one of them.</summary>
    public ImmutableArray<Module> ReachedBy(IEnumerable<string> files) => Reaching(files.SelectMany(f => Holding(f)).Select(m => m.Name));

    public Module? Named(string name) => Modules.FirstOrDefault(m => m.Name == name);

    /// <summary>
    /// <paramref name="names"/> and every module that reaches one of them through <c>uses</c>,
    /// transitively: a dependent's tests exercise what it depends on. In file order.
    /// </summary>
    public ImmutableArray<Module> Reaching(IEnumerable<string> names)
    {
        var reached = new HashSet<string>(names, StringComparer.Ordinal);
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var module in Modules)
            {
                if (!reached.Contains(module.Name) && module.Uses.Any(reached.Contains))
                    grew = reached.Add(module.Name) || grew;
            }
        }
        return [.. Modules.Where(m => reached.Contains(m.Name))];
    }

    /// <summary>
    /// The map in <paramref name="repo"/>'s <see cref="FileName"/>, read from its <c>module</c>
    /// nodes alone (the rest of the file is the test runner's to read); null when the repository
    /// holds no such file. A file that is not KDL, or a module node it refuses, throws
    /// <see cref="ModuleMapRefusedException"/>.
    /// </summary>
    public static ModuleMap? ReadFile(string repo)
    {
        var path = PathIn(repo);
        if (!File.Exists(path)) return null;
        IReadOnlyList<KdlNode> nodes;
        try
        {
            nodes = Kdl.Parse(File.ReadAllText(path));
        }
        catch (KdlSyntaxException e)
        {
            throw new ModuleMapRefusedException(e.Line, e.Message[(e.Message.IndexOf(", ", StringComparison.Ordinal) + 2)..]);
        }
        return Read(nodes.Where(n => n.Name == NodeName));
    }

    /// <summary>The map the <c>module</c> nodes <paramref name="nodes"/> declare, read strictly.</summary>
    public static ModuleMap Read(IEnumerable<KdlNode> nodes)
    {
        var modules = new List<Module>();
        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        var usesLines = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            var (module, usesLine) = ModuleOf(node);
            if (!lines.TryAdd(module.Name, node.Line))
                throw new ModuleMapRefusedException(node.Line, $"module '{module.Name}' is declared twice (first on line {lines[module.Name]})");
            usesLines[module.Name] = usesLine;
            modules.Add(module);
        }
        foreach (var module in modules)
        {
            foreach (var used in module.Uses)
            {
                if (used == module.Name)
                    throw new ModuleMapRefusedException(usesLines[module.Name], $"module '{module.Name}' uses itself; a module's own references are never an edge");
                if (!lines.ContainsKey(used))
                    throw new ModuleMapRefusedException(usesLines[module.Name],
                        $"module '{module.Name}' uses '{used}', which this file does not declare; declare `module \"{used}\" {{ ... }}` or remove it from uses");
            }
        }
        return new ModuleMap([.. modules]);
    }

    private static (Module Module, int UsesLine) ModuleOf(KdlNode node)
    {
        if (node.Args is not [string { Length: > 0 } name] || !ModuleName().IsMatch(name))
            throw new ModuleMapRefusedException(node.Line,
                "a module takes one name: lower-case letters, digits, '-' and '_', starting with a letter or digit (`module \"billing\" { ... }`)");
        if (node.Children.Count == 0) throw new ModuleMapRefusedException(node.Line, $"module '{name}' has no block; it needs at least `paths`");
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        ImmutableArray<PathGlob>? paths = null;
        ImmutableArray<PathGlob> tests = [], models = [];
        ImmutableArray<string> names = [], uses = [];
        var usesLine = node.Line;
        foreach (var child in node.Children)
        {
            if (!ModuleNodes.Contains(child.Name))
                throw new ModuleMapRefusedException(child.Line, $"'{child.Name}' is not a node module '{name}' takes; it takes {string.Join(", ", ModuleNodes)}");
            if (!seen.TryAdd(child.Name, child.Line))
                throw new ModuleMapRefusedException(child.Line, $"{child.Name} is given twice (first on line {seen[child.Name]})");
            var values = StringsOf(child);
            switch (child.Name)
            {
                case "paths": paths = Globs(child, values); break;
                case "tests": tests = Globs(child, values); break;
                case "models": models = Globs(child, values); break;
                case "names":
                    if (values.FirstOrDefault(v => v.Any(char.IsWhiteSpace)) is { } spaced)
                        throw new ModuleMapRefusedException(child.Line, $"name '{spaced}' holds whitespace; a name is one literal word other code refers to the module by");
                    names = values;
                    break;
                default:
                    if (values.GroupBy(v => v).FirstOrDefault(g => g.Count() > 1) is { } twice)
                        throw new ModuleMapRefusedException(child.Line, $"uses names '{twice.Key}' twice");
                    uses = values;
                    usesLine = child.Line;
                    break;
            }
        }
        return (new Module(name, node.Line, paths ?? throw new ModuleMapRefusedException(node.Line, $"module '{name}' has no `paths`, which it requires"),
            names, tests, uses, models), usesLine);
    }

    private static ImmutableArray<string> StringsOf(KdlNode node)
    {
        if (node.Children.Count != 0) throw new ModuleMapRefusedException(node.Line, $"{node.Name} takes no block");
        if (node.Args.Any(a => a is not string { Length: > 0 }))
            throw new ModuleMapRefusedException(node.Line, $"{node.Name} takes quoted non-empty strings only");
        if (node.Args.Count == 0) throw new ModuleMapRefusedException(node.Line, $"{node.Name} needs a value");
        return [.. node.Args.Cast<string>()];
    }

    private static ImmutableArray<PathGlob> Globs(KdlNode node, ImmutableArray<string> values) =>
        [.. values.Select(v => PathGlob.TryParse(v, out var why) ?? throw new ModuleMapRefusedException(node.Line, $"{node.Name} '{v}': {why}"))];

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$")]
    private static partial Regex ModuleName();
}

/// <summary>A module node was refused at <see cref="Line"/>; <see cref="Detail"/> says why, without the line.</summary>
public sealed class ModuleMapRefusedException(int line, string message) : Exception($"{ModuleMap.FileName} line {line}: {message}")
{
    public int Line { get; } = line;

    public string Detail { get; } = message;
}
