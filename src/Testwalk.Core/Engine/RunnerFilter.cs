using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Testwalk.Config;
using Testwalk.Drivers.Builtin;

namespace Testwalk.Engine;

/// <summary>A <c>run</c> tier's runner (one of <see cref="Drivers.TierDriver.Builtins"/>) and the test files it owns, as the file declares them (<c>runner "vitest"</c>, <c>tests "web/**/*.test.ts"</c>).</summary>
public sealed record TierRunner(string Name, ImmutableArray<PathGlob> Tests);

/// <summary>
/// Turns a selection into the filters of a <c>run</c> tier's own runner. A path becomes what selects the tests declared in the files it
/// holds; a name, as the runner's TRX or JUnit report prints it, becomes what selects that test again. Which files declare what is read
/// from their text, so nothing is built or started; a filter may then hold a test too many, and never one too few without saying so:
/// a file that is the tier's and declares nothing the runner could be kept to makes the tier run whole.
/// </summary>
public static class RunnerFilter
{
    /// <summary>
    /// <paramref name="run"/> as it runs the selected tests: null when the tier owns none of them, and <paramref name="run"/> unchanged
    /// when it owns some that its runner cannot be kept to.
    /// </summary>
    public static ImmutableArray<string>? Of(TierRunner runner, string repo, ImmutableArray<string> run, TestSelection selection)
    {
        var files = TestFile.Owned(repo, runner.Tests);
        Runner kind = runner.Name switch
        {
            "dotnet" => new Dotnet(repo),
            "go" => new Go(),
            "gtest" => new Gtest(),
            "ctest" => new Ctest(),
            "vitest" => new Vitest(),
            "playwright" => new Playwright(),
            "cargo" => new Cargo(),
            _ => throw new ArgumentOutOfRangeException(nameof(runner), runner.Name, "a runner the file reader admitted has no filter"),
        };
        var terms = new List<Term>();
        var (owns, whole) = (false, false);
        foreach (var item in selection.Items)
        {
            if (item.Path is null)
            {
                var named = kind.Named(item.Text, files).ToArray();
                owns |= named.Length > 0;
                terms.AddRange(named);
                continue;
            }
            foreach (var file in files.Where(f => item.Holds(f.Path)))
            {
                var declared = kind.In(file).ToArray();
                (owns, whole) = (true, whole || declared.Length == 0);
                terms.AddRange(declared);
            }
        }
        if (!owns) return null;
        if (whole) return run;
        var argv = kind.Run(run, [.. terms.Distinct()]);
        // More than a command line takes: the whole tier is right as well, only slow.
        return argv.Any(a => a.Length > kind.Budget) || argv.Sum(a => a.Length + 1) > ToolProcess.ArgumentBudget ? run : argv;
    }

    /// <summary>One thing to run: a pattern in the runner's own terms, in <see cref="File"/> (a full path) where the runner takes files. <see cref="Exact"/>: one test's whole name.</summary>
    private sealed record Term(string Pattern, bool Exact = false, string? File = null);

    /// <summary>A file the tier owns: its path from the repository, and its text.</summary>
    private sealed class TestFile(string path, string full)
    {
        private string? _text;

        public string Path => path;

        public string Full => full;

        public string Text => _text ??= System.IO.File.ReadAllText(full);

        public static ImmutableArray<TestFile> Owned(string repo, ImmutableArray<PathGlob> tests)
        {
            var root = System.IO.Path.GetFullPath(repo);
            var found = new List<TestFile>();
            var folders = new Stack<string>([root]);
            while (folders.TryPop(out var folder))
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    if (entry is DirectoryInfo directory)
                    {
                        // A link may lead back up, and what git and npm keep is nobody's test.
                        if (directory.LinkTarget is null && directory.Name is not (".git" or "node_modules")) folders.Push(directory.FullName);
                        continue;
                    }
                    var path = System.IO.Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                    if (tests.Any(g => g.Matches(path))) found.Add(new TestFile(path, entry.FullName));
                }
            }
            return [.. found.OrderBy(f => f.Path, StringComparer.Ordinal)];
        }
    }

    private abstract class Runner
    {
        /// <summary>The longest one argument may be.</summary>
        public virtual int Budget => ToolProcess.ArgumentBudget;

        /// <summary>What selects the tests <paramref name="file"/> declares; none when it declares none this can name.</summary>
        public abstract IEnumerable<Term> In(TestFile file);

        /// <summary>What selects the test a report calls <paramref name="name"/>; none when no file of the tier's declares it.</summary>
        public abstract IEnumerable<Term> Named(string name, ImmutableArray<TestFile> files);

        /// <summary>The command kept to <paramref name="terms"/>.</summary>
        public abstract ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms);
    }

    // `args` ahead of the first `separator` in `run`, or at its end.
    private static ImmutableArray<string> Before(ImmutableArray<string> run, string separator, params string[] args) =>
        run.IndexOf(separator) is var at and >= 0 ? run.InsertRange(at, args) : run.AddRange(args);

    // xUnit's names: Namespace.Class.Method, a nested class as Outer+Inner, a theory's arguments in parentheses after the method.
    private sealed class Dotnet(string repo) : Runner
    {
        private static readonly Regex Class = new(@"\b(?:class|record)\s+(?<class>[A-Za-z_]\w*)", RegexOptions.CultureInvariant);
        private static readonly Regex Namespace = new(@"^\s*namespace\s+(?<name>[\w.]+)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private static readonly Regex Method = new(@"\G[\s\S]*?\b(?:public|internal)\b[^;{}(]*?\b(?<name>\w+)\s*(?:<[^>()]*>)?\s*\(", RegexOptions.CultureInvariant);

        public override IEnumerable<Term> In(TestFile file) => Classes(file).Select(c => new Term(c.Full + "."))
            // A class nested in one of them has a + where a method has its dot.
            .Concat(Classes(file).Select(c => new Term(c.Full + "+")));

        public override IEnumerable<Term> Named(string name, ImmutableArray<TestFile> files)
        {
            var method = DotnetDriver.MethodOf(name);
            if (method.LastIndexOf('.') is var dot and > 0)
            {
                var type = method[..dot];
                var simple = type[(type.LastIndexOfAny(['.', '+']) + 1)..].Split('`', '<')[0];
                if (files.Any(f => Classes(f).Any(c => c.Name == simple))) return [new Term(method, Exact: true)];
            }
            else if (files.Any(f => Regex.IsMatch(f.Text, $@"\w\s+{Regex.Escape(method)}\s*\("))) return [new Term("." + method)];
            // A test with a name of its own (DisplayName = "..."): its method is the next one declared.
            return [.. files.SelectMany(f => new[] { name, method }.Distinct().SelectMany(n => Displayed(f, n))).Distinct()];
        }

        private static IEnumerable<Term> Displayed(TestFile file, string name)
        {
            var literal = $"DisplayName = \"{name}\"";
            for (var at = file.Text.IndexOf(literal, StringComparison.Ordinal); at >= 0; at = file.Text.IndexOf(literal, at + 1, StringComparison.Ordinal))
                if (Method.Match(file.Text, at + literal.Length) is { Success: true } m && Classes(file).LastOrDefault(c => c.At < at) is { } type)
                    yield return new Term($"{type.Name}.{m.Groups["name"].Value}");
        }

        private sealed record Declared(string Name, string Full, int At);

        private static IEnumerable<Declared> Classes(TestFile file)
        {
            var namespaces = Namespace.Matches(file.Text);
            foreach (Match m in Class.Matches(file.Text))
            {
                var name = m.Groups["class"].Value;
                var inside = namespaces.LastOrDefault(n => n.Index < m.Index)?.Groups["name"].Value;
                yield return new Declared(name, inside is null ? name : $"{inside}.{name}", m.Index);
            }
        }

        public override ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms)
        {
            // Filters of one kind widen each other and those of two kinds narrow, so classes are selected by their methods too.
            if (OnTestingPlatform(run))
                return [.. run, .. terms.SelectMany(t => new[] { "--filter-method", t.Exact ? t.Pattern : t.Pattern[^1] is '.' or '+' ? t.Pattern + "*" : "*" + t.Pattern })];
            var filter = string.Join('|', terms.Select(t => $"FullyQualifiedName{(t.Exact ? '=' : '~')}{t.Pattern}"));
            // VSTest takes one filter: the tier's own goes on holding.
            var end = run.IndexOf("--") is var dashes and >= 0 ? dashes : run.Length;
            var own = run.IndexOf("--filter");
            return own >= 0 && own + 1 < end ? run.SetItem(own + 1, $"({run[own + 1]})&({filter})") : Before(run, "--", "--filter", filter);
        }

        private bool OnTestingPlatform(ImmutableArray<string> run) =>
            run.Any(a => a is "--ignore-exit-code" or "--project" or "--solution" || a.StartsWith("--report-", StringComparison.Ordinal) || a.StartsWith("--filter-", StringComparison.Ordinal))
            || DotnetDriver.UsesTestingPlatform(repo, repo);
    }

    // gotestsum and go-junit-report: <import path>.TestName, a subtest after a slash.
    private sealed class Go : Runner
    {
        private static readonly Regex Test = new(@"^func\s+(?<name>(?:Test|Example|Fuzz)\w*)\s*\(", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private static readonly Regex Reported = new(@"(?:^|\.)(?<name>(?:Test|Example|Fuzz)\w*)(?:/.*)?$", RegexOptions.Singleline | RegexOptions.CultureInvariant);

        public override IEnumerable<Term> In(TestFile file) => Test.Matches(file.Text).Select(m => new Term(m.Groups["name"].Value));

        public override IEnumerable<Term> Named(string name, ImmutableArray<TestFile> files) =>
            Reported.Match(name) is { Success: true } m && m.Groups["name"].Value is var test && files.Any(f => In(f).Any(t => t.Pattern == test))
                ? [new Term(test)] : [];

        public override ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms) =>
            Before(run, "-args", "-run", $"^({string.Join('|', terms.Select(t => t.Pattern))})$");
    }

    // GoogleTest's declarations. A parameterised test runs as Prefix/Suite.Test/0, a typed one as Suite/0.Test.
    private sealed record GtestCase(string Suite, string Test, bool Parameters, bool Types)
    {
        private static readonly Regex Declaration = new(@"\b(?<kind>TEST|TEST_F|TEST_P|TYPED_TEST|TYPED_TEST_P)\s*\(\s*(?<suite>\w+)\s*,\s*(?<test>\w+)\s*\)", RegexOptions.CultureInvariant);

        public static IEnumerable<GtestCase> In(TestFile file) => Declaration.Matches(file.Text).Select(m => new GtestCase(m.Groups["suite"].Value, m.Groups["test"].Value,
            m.Groups["kind"].Value is "TEST_P" or "TYPED_TEST_P", m.Groups["kind"].Value.StartsWith("TYPED", StringComparison.Ordinal)));

        /// <summary>Whether <paramref name="name"/> (<c>Prefix/Suite.Test/0</c>, or <c>Suite.Test&lt;int&gt;</c> as CMake names a typed one) is a run of this test.</summary>
        public bool Runs(string name) => name.IndexOf('.') is var dot and > 0
            && name[..dot].Split('/').Contains(Suite) && name[(dot + 1)..].Split('/', '<')[0] == Test;
    }

    private sealed class Gtest : Runner
    {
        public override IEnumerable<Term> In(TestFile file) => GtestCase.In(file).SelectMany<GtestCase, Term>(c => c switch
        {
            { Types: true, Parameters: true } => [new($"*/{c.Suite}/*.{c.Test}")],
            { Types: true } => [new($"{c.Suite}/*.{c.Test}")],
            { Parameters: true } => [new($"*/{c.Suite}.{c.Test}/*"), new($"{c.Suite}.{c.Test}/*")],
            _ => [new($"{c.Suite}.{c.Test}")],
        });

        public override IEnumerable<Term> Named(string name, ImmutableArray<TestFile> files) =>
            files.Any(f => GtestCase.In(f).Any(c => c.Runs(name))) ? [new Term(name)] : [];

        public override ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms) =>
            [.. run, $"--gtest_filter={string.Join(':', terms.Select(t => t.Pattern))}"];
    }

    // CTest names a test itself (add_test) or after its GoogleTest (gtest_discover_tests). Its JUnit has the name as the class too.
    private sealed class Ctest : Runner
    {
        private static readonly Regex AddTest = new(@"\badd_test\s*\(\s*(?:NAME\s+)?(?:""(?<name>[^""$]+)""|(?<name>[^\s""()$]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public override int Budget => CtestDriver.PatternBudget;

        // CMake's expressions hold 32 groups, so a pattern has none.
        public override IEnumerable<Term> In(TestFile file) => AddTest.Matches(file.Text).Select(m => new Term(Regex.Escape(m.Groups["name"].Value)))
            .Concat(GtestCase.In(file).SelectMany<GtestCase, Term>(c => c.Types ? [new($".*{c.Suite}/.*\\.{c.Test}.*"), new($".*{c.Suite}\\.{c.Test}<.*")]
                : [new(c.Parameters ? $".*{c.Suite}\\.{c.Test}/.*" : $"{c.Suite}\\.{c.Test}")]));

        public override IEnumerable<Term> Named(string name, ImmutableArray<TestFile> files)
        {
            var half = name.Length / 2;
            string[] readings = name.Length % 2 == 1 && name[half] == '.' && name[..half] == name[(half + 1)..] ? [name[..half], name] : [name];
            // A declared test first: a suite and a test of one name (Twin.Twin) also read as a word printed twice.
            var declared = readings.Where(n => files.Any(f => GtestCase.In(f).Any(c => c.Runs(n))));
            return declared.Concat(readings.Where(n => files.Any(f => Regex.IsMatch(f.Text, $@"(?<![\w.-]){Regex.Escape(n)}(?![\w.-])"))))
                .Take(1).Select(n => new Term(Regex.Escape(n)));
        }

        public override ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms) =>
            [.. run, "-R", $"^({string.Join('|', terms.Select(t => t.Pattern))})$"];
    }

    // Vitest and Playwright report a test as <file>.<describe> > <test>, the file from a folder of their own, and take files on the command line.
    private abstract class Script(string between) : Runner
    {
        public override IEnumerable<Term> In(TestFile file) => [new Term("", File: file.Full)];

        public override IEnumerable<Term> Named(string name, ImmutableArray<TestFile> files)
        {
            // The longest end of a file's path that the name begins with says the file.
            var placed = files.Select(f => (File: f, End: Ends(f.Path).FirstOrDefault(e => name == e || name.StartsWith(e + ".", StringComparison.Ordinal) || name.StartsWith(e + " > ", StringComparison.Ordinal))))
                .Where(p => p.End is not null).ToArray();
            if (placed.Length > 0)
            {
                var longest = placed.Max(p => p.End!.Length);
                var inFile = name[longest..] is not { Length: > 0 } rest ? "" : rest[0] == '.' ? rest[1..] : rest[3..];
                return placed.Where(p => p.End!.Length == longest)
                    .Select(p => new Term(inFile.Length == 0 ? "" : Start(p.End!) + Titles(inFile), File: p.File.Full));
            }
            // Without its file: those that hold the test's title as a string.
            var title = Regex.Escape(name.Split([" > ", " › "], StringSplitOptions.None)[^1]);
            return files.Where(f => Regex.IsMatch(f.Text, $"(['\"`]){title}\\1")).Select(f => new Term($"(^| ){Titles(name)}", File: f.Full));
        }

        private static IEnumerable<string> Ends(string path)
        {
            yield return path;
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1)) yield return path[(slash + 1)..];
        }

        // The runner matches the titles joined by spaces. One may hold the separator itself, so either is taken.
        private string Titles(string name) => Regex.Escape(name).Replace(Regex.Escape(between), $"( |{Regex.Escape(between)})", StringComparison.Ordinal);

        /// <summary>What the runner matches ahead of the titles of a test in <paramref name="file"/>, so that no title that only ends the same is taken.</summary>
        protected abstract string Start(string file);

        protected static ImmutableArray<string> Files(ImmutableArray<Term> terms) => [.. terms.Select(t => t.File!).Distinct()];

        // One file wanted whole leaves no pattern: it would hold for that file too.
        protected static string? Pattern(ImmutableArray<Term> terms, string end) =>
            terms.Any(t => t.Pattern.Length == 0) ? null : $"({string.Join('|', terms.Select(t => t.Pattern).Distinct())}){end}";
    }

    private sealed class Vitest() : Script(" > ")
    {
        // Vitest 1 puts a space ahead of a title outside any describe.
        protected override string Start(string file) => "^ ?";

        public override ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms) =>
            [.. run, .. Pattern(terms, "$") is { } pattern ? ["--testNamePattern", pattern] : (string[])[], .. Files(terms)];
    }

    private sealed class Playwright() : Script(" › ")
    {
        // The project's name and the file come first.
        protected override string Start(string file) => $"(^| ){Regex.Escape(file)} ";

        // Its file arguments are expressions, and a test's tags follow its title.
        public override ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms) =>
            [.. run, .. Pattern(terms, "( |$)") is { } pattern ? ["--grep", pattern] : (string[])[], .. Files(terms).Select(f => Regex.Escape(f.Replace('\\', '/')))];
    }

    // libtest's names are module paths (money::tests::adds); nextest's JUnit puts <package>::<target> and a dot before them.
    private sealed class Cargo : Runner
    {
        private static readonly Regex Test = new(@"#\[\s*(?:\w+::)*(?:test|rstest|test_case)\b[^\]]*\](?:\s*#\[[^\]]*\]|\s*//[^\n]*)*\s*(?:pub(?:\([^)]*\))?\s+)?(?:async\s+)?fn\s+(?<name>\w+)", RegexOptions.CultureInvariant);

        public override IEnumerable<Term> In(TestFile file) => Module(file.Path) is { } module ? [new Term(module + "::")]
            : Test.Matches(file.Text).Select(m => new Term(m.Groups["name"].Value));

        public override IEnumerable<Term> Named(string name, ImmutableArray<TestFile> files)
        {
            var test = name[(name.LastIndexOf('.') + 1)..];
            // The last part may be a case of a parameterised test, which is a module of the function's name.
            return files.Any(f => test.Split("::").Any(part => Regex.IsMatch(f.Text, $@"\bfn\s+{Regex.Escape(part)}\b"))) ? [new Term(test, Exact: true)] : [];
        }

        // The module a file under src/ is; null for a crate's root and for a test target, whose tests have no module before them.
        private static string? Module(string path)
        {
            var at = path.StartsWith("src/", StringComparison.Ordinal) ? 0 : path.LastIndexOf("/src/", StringComparison.Ordinal) + 1;
            if (!path.EndsWith(".rs", StringComparison.Ordinal) || (at == 0 && !path.StartsWith("src/", StringComparison.Ordinal))) return null;
            var parts = path[(at + 4)..^3].Split('/');
            if (parts[^1] == "mod") parts = parts[..^1];
            return parts is [] or ["lib"] or ["main"] or ["bin", ..] ? null : string.Join("::", parts);
        }

        public override ImmutableArray<string> Run(ImmutableArray<string> run, ImmutableArray<Term> terms)
        {
            if (run.Contains("nextest"))
                return Before(run, "--", "-E", string.Join(" + ", terms.Select(t => t.Exact ? $"test(={t.Pattern})"
                    : t.Pattern.EndsWith("::", StringComparison.Ordinal) ? $"test(/^{t.Pattern}/)" : $"test(/(^|::){t.Pattern}(::|$)/)")));
            // libtest matches parts of names, unless every filter is a whole one.
            return [.. run, .. run.Contains("--") ? [] : (string[])["--"], .. terms.All(t => t.Exact) ? ["--exact"] : (string[])[], .. terms.Select(t => t.Pattern)];
        }
    }
}
