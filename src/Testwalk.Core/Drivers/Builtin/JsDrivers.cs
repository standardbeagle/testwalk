using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Testwalk.Drivers.Builtin;

/// <summary>What the two JavaScript drivers share: a project directory, the live reporter they write out, and an import graph.</summary>
public abstract partial class JsDriver : IBuiltinDriver
{
    protected string Root { get; private set; } = ".";

    /// <summary>The project's directory (where its config and node_modules are), relative to the root.</summary>
    protected string Project { get; private set; } = ".";

    protected ImmutableArray<string> Flags { get; private set; } = [];

    protected ImmutableArray<DriverTest> Listed { get; set; } = [];

    public abstract string Name { get; }

    public bool HasGraph => true;

    protected abstract string ReporterResource { get; }

    protected string ProjectDirectory => Path.GetFullPath(Path.Combine(Root, Project));

    public Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct)
    {
        Root = root;
        if (!args.IsEmpty && !args[0].StartsWith('-'))
        {
            Project = args[0];
            Flags = args[1..];
        }
        else Flags = args;
        return Task.CompletedTask;
    }

    public abstract Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct);

    public abstract Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct);

    /// <summary>
    /// The listed tests whose file imports a changed file, directly or through other relative imports. Only
    /// relative specifiers (<c>./</c>, <c>../</c>) are followed: a package import is not the repository's code.
    /// </summary>
    public Task<ImmutableArray<string>> GraphAsync(ImmutableArray<string> changed, CancellationToken ct)
    {
        var changedSet = changed.Select(c => c.Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var cache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        return Task.FromResult(Listed.Where(t => t.File is { } f && (changedSet.Contains(f) || Imports(f, cache).Any(changedSet.Contains)))
            .Select(t => t.Id).ToImmutableArray());
    }

    /// <summary>Writes the reporter beside the run's reports and returns its path.</summary>
    protected string WriteReporter(string reports)
    {
        Directory.CreateDirectory(reports);
        var path = Path.Combine(reports, ReporterResource);
        using var stream = typeof(JsDriver).Assembly.GetManifestResourceStream($"Testwalk.Drivers.Reporters/{ReporterResource}")
            ?? throw new InvalidOperationException($"testwalk carries no {ReporterResource}");
        using var file = File.Create(path);
        stream.CopyTo(file);
        return path;
    }

    protected string Relative(string path) =>
        Path.GetRelativePath(Root, Path.IsPathRooted(path) ? path : Path.Combine(ProjectDirectory, path)).Replace('\\', '/');

    /// <summary>The node tool to run: the project's own when installed, else <c>npx</c>.</summary>
    protected ImmutableArray<string> Tool(string bin) =>
        File.Exists(Path.Combine(ProjectDirectory, "node_modules", ".bin", bin)) ? [Path.Combine(ProjectDirectory, "node_modules", ".bin", bin)] : ["npx", "--no-install", bin];

    protected static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    protected static double? Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    protected static IEnumerable<JsonElement> Events(string line)
    {
        const string marker = "@@testwalk ";
        var at = line.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) yield break;
        JsonElement parsed;
        try
        {
            using var doc = JsonDocument.Parse(line[(at + marker.Length)..]);
            parsed = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            yield break;
        }
        yield return parsed;
    }

    private HashSet<string> Imports(string file, Dictionary<string, HashSet<string>> cache)
    {
        if (cache.TryGetValue(file, out var known)) return known;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        cache[file] = seen;
        var pending = new Stack<string>([file]);
        while (pending.Count > 0)
        {
            var at = pending.Pop();
            var full = Path.Combine(Root, at);
            if (!File.Exists(full)) continue;
            foreach (Match m in Import().Matches(File.ReadAllText(full)))
            {
                var spec = m.Groups["spec"].Value;
                if (!spec.StartsWith("./", StringComparison.Ordinal) && !spec.StartsWith("../", StringComparison.Ordinal)) continue;
                var baseDir = Path.GetDirectoryName(full)!;
                foreach (var candidate in Candidates(Path.GetFullPath(Path.Combine(baseDir, spec))))
                {
                    if (!File.Exists(candidate)) continue;
                    var rel = Path.GetRelativePath(Root, candidate).Replace('\\', '/');
                    if (!rel.StartsWith("..", StringComparison.Ordinal) && seen.Add(rel)) pending.Push(rel);
                    break;
                }
            }
        }
        return seen;
    }

    private static IEnumerable<string> Candidates(string path)
    {
        yield return path;
        // A .js specifier in TypeScript names its .ts source.
        var stem = Regex.Replace(path, @"\.(m|c)?js$", "");
        foreach (var ext in new[] { ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".svelte" }) yield return stem + ext;
        foreach (var ext in new[] { ".ts", ".tsx", ".js", ".jsx" }) yield return Path.Combine(path, "index" + ext);
    }

    [GeneratedRegex(@"(?:import|export)\s[^'""]*?from\s*['""](?<spec>[^'""]+)['""]|import\s*\(\s*['""](?<spec>[^'""]+)['""]\s*\)|require\s*\(\s*['""](?<spec>[^'""]+)['""]\s*\)|import\s+['""](?<spec>[^'""]+)['""]")]
    private static partial Regex Import();
}

/// <summary>
/// Vitest: <c>vitest list --json</c> to list, <c>vitest run</c> with testwalk's reporter to run (each result
/// streamed as Vitest finishes it), and the import graph. Arguments: the project directory (default the
/// root), then any further vitest flags. A test id is <c>&lt;file&gt; &gt; &lt;describe&gt; &gt; &lt;test&gt;</c>.
/// </summary>
public sealed class VitestDriver : JsDriver
{
    public override string Name => "vitest";

    protected override string ReporterResource => "vitest-reporter.mjs";

    public override async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct)
    {
        var output = await ToolProcess.OutputAsync([.. Tool("vitest"), "list", "--json", .. Flags], ProjectDirectory, ct);
        var start = output.IndexOf('[');
        using var doc = JsonDocument.Parse(start < 0 ? "[]" : output[start..]);
        Listed = [.. doc.RootElement.EnumerateArray().Select(t =>
        {
            var file = Relative(Str(t, "file")!);
            var name = Str(t, "name")!;
            return new DriverTest($"{file} > {name}", name, file, Str(t, "projectName"));
        })];
        return Listed;
    }

    public override async Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit,
        CancellationToken ct)
    {
        var wanted = Listed.Where(t => ids.Contains(t.Id)).ToDictionary(t => t.Id);
        if (wanted.Count == 0) return (0, null);
        var reporter = WriteReporter(reports);
        var files = wanted.Values.Select(t => Path.GetRelativePath(ProjectDirectory, Path.Combine(Root, t.File!)).Replace('\\', '/')).Distinct().ToArray();
        var pattern = string.Join('|', wanted.Values.Select(t => Regex.Escape(t.Name!.Split(" > ")[^1])).Distinct());
        var reported = new HashSet<string>();
        var result = await ToolProcess.RunAsync([.. Tool("vitest"), "run", $"--reporter={reporter}", "--testNamePattern", pattern, .. Flags, .. files],
            ProjectDirectory, async line =>
            {
                foreach (var e in Events(line))
                {
                    var id = $"{Relative(Str(e, "file")!)} > {Str(e, "name")}";
                    if (!wanted.ContainsKey(id) || !reported.Add(id)) continue;
                    var outcome = Str(e, "state") switch { "passed" => DriverOutcome.Pass, "failed" => DriverOutcome.Fail, _ => DriverOutcome.Skip };
                    await emit(new DriverEvent(id, outcome, Num(e, "duration") / 1000, Str(e, "message"), Str(e, "stack"),
                        ["npx", "vitest", "run", files.Length == 1 ? files[0] : wanted[id].File!, "--testNamePattern", Regex.Escape(wanted[id].Name!.Split(" > ")[^1])]));
                }
            }, ct);
        foreach (var id in wanted.Keys.Where(i => !reported.Contains(i)))
            await emit(new DriverEvent(id, DriverOutcome.Fail, null, $"vitest exited {result.ExitCode} without reporting this test", ToolProcess.Tail(result.Printed), []));
        return (result.ExitCode, null);
    }
}

/// <summary>
/// Playwright: <c>playwright test --list --reporter=json</c> to list, <c>playwright test</c> with testwalk's
/// reporter to run (each result streamed as Playwright finishes it), and the import graph. Arguments: the project
/// directory (default the root), then any further playwright flags. A test id is
/// <c>&lt;file&gt; &gt; &lt;describe&gt; &gt; &lt;test&gt;</c>.
/// </summary>
public sealed class PlaywrightDriver : JsDriver
{
    public override string Name => "playwright";

    protected override string ReporterResource => "playwright-reporter.mjs";

    public override async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct)
    {
        var output = await ToolProcess.OutputAsync([.. Tool("playwright"), "test", "--list", "--reporter=json", .. Flags], ProjectDirectory, ct);
        var start = output.IndexOf('{');
        using var doc = JsonDocument.Parse(output[start..]);
        var rootDir = doc.RootElement.TryGetProperty("config", out var config) && Str(config, "rootDir") is { } r ? r : ProjectDirectory;
        var tests = new Dictionary<string, DriverTest>(StringComparer.Ordinal);
        void Walk(JsonElement suite, string? file, ImmutableArray<string> titles)
        {
            var suiteFile = Str(suite, "file") ?? file;
            foreach (var spec in suite.TryGetProperty("specs", out var specs) ? specs.EnumerateArray() : Enumerable.Empty<JsonElement>())
            {
                var f = Relative(Path.Combine(rootDir, Str(spec, "file") ?? suiteFile!));
                var name = string.Join(" > ", titles.Add(Str(spec, "title")!));
                var id = $"{f} > {name}";
                // One test in several projects (chromium, firefox) is one id, reported once for each: a pass of the first is not yet its result.
                var several = spec.TryGetProperty("tests", out var each) && each.GetArrayLength() > 1;
                if (!tests.TryAdd(id, new DriverTest(id, name, f, Repeats: several))) tests[id] = tests[id] with { Repeats = true };
            }
            foreach (var child in suite.TryGetProperty("suites", out var suites) ? suites.EnumerateArray() : Enumerable.Empty<JsonElement>())
                Walk(child, suiteFile, titles.Add(Str(child, "title")!));
        }
        foreach (var suite in doc.RootElement.GetProperty("suites").EnumerateArray()) Walk(suite, Str(suite, "file"), []);
        Listed = [.. tests.Values];
        return Listed;
    }

    public override async Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit,
        CancellationToken ct)
    {
        var wanted = Listed.Where(t => ids.Contains(t.Id)).ToDictionary(t => t.Id);
        if (wanted.Count == 0) return (0, null);
        var reporter = WriteReporter(reports);
        var files = wanted.Values.Select(t => Path.GetRelativePath(ProjectDirectory, Path.Combine(Root, t.File!)).Replace('\\', '/')).Distinct().ToArray();
        var pattern = string.Join('|', wanted.Values.Select(t => Regex.Escape(t.Name!.Split(" > ")[^1])).Distinct());
        var reported = new HashSet<string>();
        // Failed tries Playwright said it would run again, by its own id (one per project and repeat); that one's later pass or final failure settles it.
        var open = new Dictionary<(string Id, string? Case), DriverEvent>();
        var result = await ToolProcess.RunAsync([.. Tool("playwright"), "test", $"--reporter={reporter}", "--grep", pattern, .. Flags, .. files],
            ProjectDirectory, async line =>
            {
                foreach (var e in Events(line))
                {
                    var titles = e.TryGetProperty("titles", out var t) ? t.EnumerateArray().Select(x => x.GetString()!).ToArray() : [];
                    var id = $"{Relative(Str(e, "file")!)} > {string.Join(" > ", titles)}";
                    if (!wanted.ContainsKey(id)) continue;
                    var status = Str(e, "status");
                    var outcome = status == Str(e, "expected") && status != "skipped" ? DriverOutcome.Pass
                        : status == "skipped" ? DriverOutcome.Skip : DriverOutcome.Fail;
                    var told = new DriverEvent(id, outcome, Num(e, "duration"), Str(e, "message"), Str(e, "stack"),
                        ["npx", "playwright", "test", wanted[id].File!, "--grep", Regex.Escape(titles[^1])]);
                    var key = (id, Str(e, "case"));
                    if (e.TryGetProperty("again", out var again) && again.ValueKind == JsonValueKind.True)
                    {
                        open[key] = told;
                        continue;
                    }
                    if (outcome != DriverOutcome.Skip) open.Remove(key);
                    reported.Add(id);
                    await emit(told);
                }
            }, ct);
        // The run ended before the promised try (a failure limit, a skipped group): the failure it had is the result.
        foreach (var (key, failure) in open)
        {
            reported.Add(key.Id);
            await emit(failure);
        }
        foreach (var id in wanted.Keys.Where(i => !reported.Contains(i)))
            await emit(new DriverEvent(id, DriverOutcome.Fail, null, $"playwright exited {result.ExitCode} without reporting this test", ToolProcess.Tail(result.Printed), []));
        return (result.ExitCode, null);
    }
}
