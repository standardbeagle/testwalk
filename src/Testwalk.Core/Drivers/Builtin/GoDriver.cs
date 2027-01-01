using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Testwalk.Reports;

namespace Testwalk.Drivers.Builtin;

/// <summary>
/// Go's tests through the go tool: <c>go test -list</c> to list (each test's file found in its package's test
/// files), <c>go test -json -run '^(A|B)$'</c> per package to run, each test's result streamed as go reports it,
/// and <c>go list -deps</c> for the graph: a changed file reaches every test package that is its package or
/// depends on it. Arguments: the package patterns (default <c>./...</c>), then, after <c>--</c>, flags for
/// <c>go test</c>. A test id is <c>&lt;import path&gt;.&lt;TestName&gt;</c>. With <c>-race</c> among the flags, a race fails the
/// test its stacks name, and one of no test is a failed result of its own (<see cref="RaceReports"/>).
/// </summary>
public sealed partial class GoDriver : IBuiltinDriver
{
    private string _root = ".";
    private ImmutableArray<string> _patterns = ["./..."];
    private ImmutableArray<string> _flags = [];
    private Task<ImmutableArray<GoPackage>>? _packages;

    public string Name => "go";

    public bool HasGraph => true;

    /// <summary>Packages run side by side, as <c>go test ./...</c> itself runs them; testwalk never runs two parts of one at once.</summary>
    public bool Parallel => true;

    public IEnumerable<ImmutableArray<string>> Parts(ImmutableArray<string> ids) =>
        InTurn(ids).Select(p => p.Names.Select(n => $"{p.Package}.{n}").ToImmutableArray());

    private sealed record GoPackage(string ImportPath, string Dir, ImmutableArray<string> TestFiles, ImmutableArray<string> Deps);

    public Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct)
    {
        _root = root;
        var split = args.IndexOf("--");
        var patterns = split < 0 ? args : args[..split];
        _flags = split < 0 ? [] : args[(split + 1)..];
        if (!patterns.IsEmpty) _patterns = patterns;
        return Task.CompletedTask;
    }

    public async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct)
    {
        var tests = ImmutableArray.CreateBuilder<DriverTest>();
        var packages = await PackagesAsync(ct);
        var output = await ToolProcess.OutputAsync(["go", "test", "-list", ".", "-json", .. _patterns], _root, ct, ok: c => c is 0 or 1);
        foreach (var line in ToolProcess.Lines(output))
        {
            if (!line.StartsWith('{')) continue;
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            if (Str(e, "Action") != "output" || Str(e, "Package") is not { } pkg || Str(e, "Output")?.Trim() is not { } name) continue;
            if (!TestName().IsMatch(name)) continue;
            // A race can fail a test after its pass was printed, so with the detector a pass is one when the package has ended.
            tests.Add(new DriverTest($"{pkg}.{name}", name, FileOf(packages, pkg, name), pkg, pkg, Splits: true, Repeats: _flags.Contains("-race")));
        }
        return tests.ToImmutable();
    }

    public async Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct)
    {
        var worst = 0;
        foreach (var (package, names) in InTurn(ids))
        {
            var output = new Dictionary<string, StringBuilder>();
            var reported = new HashSet<string>();
            var failed = new HashSet<string>(StringComparer.Ordinal);
            // go gives a race's report to whichever test prints at that moment, so races are read from all the package printed.
            var printed = new StringBuilder();
            var told = new HashSet<(string Race, string? Test)>();
            var raced = false;
            var pattern = $"^({string.Join('|', names.Select(Regex.Escape))})$";
            var result = await ToolProcess.RunAsync(["go", "test", "-json", "-count=1", "-run", pattern, .. _flags, package], _root, async line =>
            {
                if (!line.StartsWith('{')) return;
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                var action = Str(e, "Action");
                if (action == "output" && Str(e, "Output") is { } said)
                {
                    printed.Append(said);
                    raced |= RaceReports.Starts(said);
                }
                if (Str(e, "Test") is not { } test || test.Contains('/')) return;
                if (action == "output")
                {
                    (output.TryGetValue(test, out var b) ? b : output[test] = new StringBuilder()).Append(Str(e, "Output"));
                    return;
                }
                DriverOutcome? outcome = action switch { "pass" => DriverOutcome.Pass, "fail" => DriverOutcome.Fail, "skip" => DriverOutcome.Skip, _ => null };
                if (outcome is not { } o) return;
                reported.Add(test);
                var text = output.TryGetValue(test, out var kept) ? kept.ToString() : null;
                string? message = null;
                var raceFailed = false;
                if (o != DriverOutcome.Fail) text = null;
                else
                {
                    failed.Add($"{package}.{test}");
                    RaceReport[] races = raced ? RaceReports.Read(printed.ToString()).Where(r => r.Functions.Select(TestIn).Contains(test) && told.Add((r.Name, test))).ToArray() : [];
                    raceFailed = races.Length > 0;
                    message = races.Length > 0 ? RaceEvents.Message(races) : FirstFailureLine(text);
                    foreach (var race in races.Where(r => text?.Contains(r.Report, StringComparison.Ordinal) != true)) text += race.Report + "\n";
                }
                await emit(new DriverEvent($"{package}.{test}", o, e.TryGetProperty("Elapsed", out var el) ? el.GetDouble() : null, message, text, Again(test), raceFailed));
            }, ct);
            worst = Math.Max(worst, result.ExitCode);
            ImmutableArray<string> Again(string? test) => ["go", "test", "-count=1", "-run", test is null ? pattern : $"^{test}$", .. _flags, package];
            await RaceEvents.TellAsync(RaceReports.Read(printed.ToString()).Where(r => !r.Functions.Any(f => told.Contains((r.Name, TestIn(f))))),
                r => r.Functions.Select(TestIn).Where(names.Contains).Select(t => $"{package}.{t}").FirstOrDefault(t => !failed.Contains(t)),
                failed, package, id => Again(id?[(package.Length + 1)..]), emit);
            // A package that did not build reports no test: each asked of it failed, with the build's words.
            foreach (var name in names.Where(n => !reported.Contains(n) && !failed.Contains($"{package}.{n}")))
                await emit(new DriverEvent($"{package}.{name}", DriverOutcome.Fail, null,
                    $"go test reported no result for {name} (exit {result.ExitCode}); the package may not build", ToolProcess.Tail(result.Printed), Again(name)));
        }
        return (worst, null);
    }

    public async Task<ImmutableArray<string>> GraphAsync(ImmutableArray<string> changed, CancellationToken ct)
    {
        var packages = await PackagesAsync(ct);
        var changedPackages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in changed)
        {
            var dir = Path.GetFullPath(Path.GetDirectoryName(Path.Combine(_root, file)) ?? _root);
            foreach (var p in packages.Where(p => p.Dir == dir)) changedPackages.Add(p.ImportPath);
        }
        var reached = packages.Where(p => changedPackages.Contains(p.ImportPath) || p.Deps.Any(changedPackages.Contains)).Select(p => p.ImportPath).ToHashSet();
        return reached.Count == 0 ? [] : [.. _listed.Where(t => reached.Contains(t.Package)).Select(t => t.Id)];
    }

    private ImmutableArray<(string Id, string Package)> _listed => [.. _cache];

    private readonly List<(string Id, string Package)> _cache = [];

    private string? FileOf(ImmutableArray<GoPackage> packages, string pkg, string name)
    {
        _cache.Add(($"{pkg}.{name}", pkg));
        if (packages.FirstOrDefault(p => p.ImportPath == pkg) is not { } package) return null;
        var declaration = new Regex($@"^func {Regex.Escape(name)}\(", RegexOptions.Multiline);
        foreach (var file in package.TestFiles)
        {
            var path = Path.Combine(package.Dir, file);
            if (File.Exists(path) && declaration.IsMatch(File.ReadAllText(path)))
                return Path.GetRelativePath(_root, path).Replace('\\', '/');
        }
        return null;
    }

    // Asked for once, and only to list and to relate: a driver that runs one batch does not pay for it.
    private Task<ImmutableArray<GoPackage>> PackagesAsync(CancellationToken ct) => _packages ??= ReadPackagesAsync(ct);

    private async Task<ImmutableArray<GoPackage>> ReadPackagesAsync(CancellationToken ct)
    {
        var format = "{{.ImportPath}}\t{{.Dir}}\t{{join .TestGoFiles \",\"}},{{join .XTestGoFiles \",\"}}\t{{join .Deps \",\"}},{{join .TestImports \",\"}},{{join .XTestImports \",\"}}";
        var output = await ToolProcess.OutputAsync(["go", "list", "-e", "-f", format, .. _patterns], _root, ct);
        return [.. ToolProcess.Lines(output).Select(l => l.Split('\t')).Where(p => p.Length == 4).Select(p => new GoPackage(p[0], p[1],
            [.. p[2].Split(',', StringSplitOptions.RemoveEmptyEntries)], [.. p[3].Split(',', StringSplitOptions.RemoveEmptyEntries)]))];
    }

    /// <summary>The packages to run, one after the other, as they follow in <paramref name="ids"/>: one that is cut in two comes twice, its slow tests later.</summary>
    private static IEnumerable<(string Package, string[] Names)> InTurn(ImmutableArray<string> ids)
    {
        var tests = ids.Select(Split).ToArray();
        for (int from = 0, to; from < tests.Length; from = to)
        {
            for (to = from + 1; to < tests.Length && tests[to].Package == tests[from].Package;) to++;
            yield return (tests[from].Package, [.. tests[from..to].Select(t => t.Name)]);
        }
    }

    private static (string Package, string Name) Split(string id)
    {
        var dot = id.LastIndexOf('.');
        return dot < 0 ? (".", id) : (id[..dot], id[(dot + 1)..]);
    }

    /// <summary>The first name after the package in a function's (<c>example.com/shop/pay.TestPays.func1</c>): the test, when it is one's.</summary>
    private static string? TestIn(string function) => function[(function.LastIndexOf('/') + 1)..].Split('.').ElementAtOrDefault(1);

    // Another test's race can stand in this one's output: it is no reason for this failure.
    private static string? FirstFailureLine(string? output) =>
        output is null ? null : RaceReports.Read(output).Aggregate(output, (text, race) => text.Replace(race.Report, "", StringComparison.Ordinal))
            .Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("=====", StringComparison.Ordinal)
                && !l.StartsWith("=== ", StringComparison.Ordinal) && !l.StartsWith("--- ", StringComparison.Ordinal));

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"^(Test|Example)[A-Za-z0-9_]*$")]
    private static partial Regex TestName();
}
