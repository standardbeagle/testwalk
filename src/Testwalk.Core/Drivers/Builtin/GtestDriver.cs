using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Testwalk.Reports;

namespace Testwalk.Drivers.Builtin;

/// <summary>
/// GoogleTest binaries: <c>--gtest_list_tests</c> (with its JSON output for each test's file) to list,
/// <c>--gtest_filter=A.B:C.D</c> to run, each result read from the binary's own lines as it prints them
/// (<c>[       OK ] A.B (3 ms)</c>). The graph is the includes: a test is reached by a changed file its source
/// includes, directly or through other local headers, resolved against the include directories
/// <c>compile_commands.json</c> gives its source (or a <c>.cpp</c> whose header it includes). Arguments: the test
/// binaries, relative to the repository; <c>--compile-commands &lt;file&gt;</c> names the database (default:
/// <c>build/compile_commands.json</c> when it exists). A test id is <c>Suite.Test</c>, or
/// <c>&lt;binary&gt;:Suite.Test</c> when two binaries hold the same name. In a binary built with ThreadSanitizer a race fails the
/// test whose body its stacks name, which GoogleTest itself calls passed; a race of no test is a failed result of its own
/// (<see cref="RaceReports"/>).
/// </summary>
public sealed partial class GtestDriver : IBuiltinDriver
{
    private string _root = ".";
    private ImmutableArray<string> _binaries = [];
    private string? _compileCommands;
    private readonly Dictionary<string, (string Binary, string Name, string? File)> _tests = new(StringComparer.Ordinal);

    public string Name => "gtest";

    public bool HasGraph => true;

    public Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct)
    {
        _root = root;
        var binaries = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--compile-commands" && i + 1 < args.Length) _compileCommands = args[++i];
            else binaries.Add(args[i]);
        }
        if (binaries.Count == 0) throw new InvalidOperationException("the gtest driver takes the test binaries to run");
        _binaries = [.. binaries];
        _compileCommands ??= File.Exists(Path.Combine(root, "build", "compile_commands.json")) ? "build/compile_commands.json" : null;
        return Task.CompletedTask;
    }

    public async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct)
    {
        _tests.Clear();
        var found = new List<(string Binary, string Name, string? File)>();
        foreach (var binary in _binaries)
        {
            var json = Path.Combine(Path.GetTempPath(), $"testwalk-gtest-list-{Guid.NewGuid():N}.json");
            try
            {
                var stdout = await ToolProcess.OutputAsync([Executable(binary), "--gtest_list_tests", $"--gtest_output=json:{json}"], _root, ct);
                if (File.Exists(json)) found.AddRange(FromJson(binary, File.ReadAllText(json)));
                else found.AddRange(FromText(binary, stdout));
            }
            finally
            {
                File.Delete(json);
            }
        }
        var clashes = found.GroupBy(f => f.Name).Where(g => g.Select(f => f.Binary).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var f in found)
        {
            var id = clashes.Contains(f.Name) ? $"{f.Binary}:{f.Name}" : f.Name;
            _tests[id] = f;
        }
        // A race is told when the binary has ended, after the pass GoogleTest printed: only then is it one.
        var watched = _binaries.Where(b => HoldsThreadSanitizer(Executable(b))).ToHashSet(StringComparer.Ordinal);
        return [.. _tests.Select(t => new DriverTest(t.Key, t.Value.Name, t.Value.File, t.Value.Binary, Repeats: watched.Contains(t.Value.Binary)))];
    }

    // Its name is in every such program: in the runtime's own messages, or in the library's name the program loads.
    private static bool HoldsThreadSanitizer(string path)
    {
        if (!File.Exists(path)) return false;
        const int Overlap = 32;
        using var file = File.OpenRead(path);
        var buffer = new byte[1 << 20];
        for (int kept = 0, read; (read = file.Read(buffer, kept, buffer.Length - kept)) > 0;)
        {
            var held = buffer.AsSpan(0, kept + read);
            if (held.IndexOf("__tsan_"u8) >= 0 || held.IndexOf("ThreadSanitizer"u8) >= 0) return true;
            kept = Math.Min(Overlap, held.Length);
            held[^kept..].CopyTo(buffer);
        }
        return false;
    }

    public async Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct)
    {
        var worst = 0;
        // One run per binary, cut so its filter fits one argument (ToolProcess.ArgumentBudget).
        var runs = ids.Where(_tests.ContainsKey).GroupBy(id => _tests[id].Binary)
            .SelectMany(g => ToolProcess.Chunks(g, id => _tests[id].Name.Length + 1).Select(chunk => (Binary: g.Key, Ids: chunk)));
        foreach (var (binary, chunk) in runs)
        {
            var byName = chunk.ToDictionary(id => _tests[id].Name, id => id, StringComparer.Ordinal);
            var reported = new HashSet<string>();
            var failed = new HashSet<string>(StringComparer.Ordinal);
            var current = new StringBuilder();
            var filter = string.Join(':', byName.Keys);
            var result = await ToolProcess.RunAsync([Executable(binary), $"--gtest_filter={filter}", "--gtest_color=no"], _root, async line =>
            {
                if (line.StartsWith("[ RUN      ]", StringComparison.Ordinal))
                {
                    current.Clear();
                    return;
                }
                var m = ResultLine().Match(line);
                if (!m.Success)
                {
                    current.AppendLine(line);
                    return;
                }
                var name = m.Groups["name"].Value;
                if (!byName.TryGetValue(name, out var id)) return;
                reported.Add(name);
                var outcome = m.Groups["word"].Value switch { "OK" => DriverOutcome.Pass, "SKIPPED" => DriverOutcome.Skip, _ => DriverOutcome.Fail };
                var text = current.ToString();
                if (outcome == DriverOutcome.Fail) failed.Add(id);
                await emit(new DriverEvent(id, outcome, double.Parse(m.Groups["ms"].Value, CultureInfo.InvariantCulture) / 1000,
                    outcome == DriverOutcome.Fail ? FailureMessage(text) : null, outcome == DriverOutcome.Fail ? text : null,
                    [binary, $"--gtest_filter={name}"]));
            }, ct);
            worst = Math.Max(worst, result.ExitCode);
            // The reports are on stderr, which has no order with the results on stdout: the stacks alone say whose each is.
            await RaceEvents.TellAsync(RaceReports.Read(result.Printed), r => TestOf(r, byName), failed, binary,
                id => [binary, $"--gtest_filter={(id is null ? filter : _tests[id].Name)}"], emit);
            foreach (var (name, id) in byName.Where(n => !reported.Contains(n.Key) && !failed.Contains(n.Value)))
                await emit(new DriverEvent(id, DriverOutcome.Fail, null,
                    $"{binary} exited {result.ExitCode} before it reported {name}", ToolProcess.Tail(result.Printed), [binary, $"--gtest_filter={name}"]));
        }
        return (worst, null);
    }

    public Task<ImmutableArray<string>> GraphAsync(ImmutableArray<string> changed, CancellationToken ct)
    {
        var includeDirs = IncludeDirectories();
        var changedSet = changed.Select(c => c.Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        // A changed source reaches what includes its header: foo.cpp counts as foo.h, foo.hpp, foo.hh.
        foreach (var c in changed.Where(c => c.EndsWith(".cpp") || c.EndsWith(".cc") || c.EndsWith(".cxx") || c.EndsWith(".c")))
        {
            var stem = c[..c.LastIndexOf('.')];
            foreach (var ext in new[] { ".h", ".hpp", ".hh", ".hxx" }) changedSet.Add(stem + ext);
        }
        var related = new List<string>();
        var cache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (id, test) in _tests)
        {
            if (test.File is not { } file) continue;
            var reach = Includes(file, includeDirs.GetValueOrDefault(file) ?? includeDirs.GetValueOrDefault("") ?? [], cache);
            if (changedSet.Contains(file) || reach.Any(changedSet.Contains)) related.Add(id);
        }
        return Task.FromResult(related.ToImmutableArray());
    }

    /// <summary>
    /// The one test asked for whose body <paramref name="race"/>'s stacks name: <c>TEST(Suite, Name)</c> is the class
    /// <c>Suite_Name_Test</c>. The cases of a parameterised test share one class, so of several nobody can say whose it is.
    /// </summary>
    private static string? TestOf(RaceReport race, Dictionary<string, string> byName)
    {
        var bodies = race.Functions.SelectMany(f => TestBody().Matches(f)).Select(m => m.Groups["test"].Value).ToHashSet(StringComparer.Ordinal);
        if (bodies.Count == 0) return null;
        var tests = byName.Where(n => bodies.Contains(BodyOf(n.Key))).Select(n => n.Value).Take(2).ToArray();
        return tests.Length == 1 ? tests[0] : null;
    }

    // "Prefix/Suite.Name/0" -> "Suite_Name".
    private static string BodyOf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? name : $"{name[..dot].Split('/')[^1]}_{name[(dot + 1)..].Split('/')[0]}";
    }

    [GeneratedRegex(@"(?<test>\w+)_Test::TestBody\(")]
    private static partial Regex TestBody();

    // The include directories compile_commands gives each source, relative to the root; "" holds the union.
    private Dictionary<string, List<string>> IncludeDirectories()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (_compileCommands is null || !File.Exists(Path.Combine(_root, _compileCommands))) return map;
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, _compileCommands)));
        var union = new List<string>();
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            var directory = entry.TryGetProperty("directory", out var d) ? d.GetString() ?? _root : _root;
            var file = entry.TryGetProperty("file", out var f) ? f.GetString() : null;
            if (file is null) continue;
            var words = entry.TryGetProperty("arguments", out var a)
                ? [.. a.EnumerateArray().Select(x => x.GetString() ?? "")]
                : (entry.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var dirs = new List<string>();
            for (var i = 0; i < words.Length; i++)
            {
                var w = words[i];
                string? dir = w == "-I" || w == "-isystem" || w == "-iquote" ? (i + 1 < words.Length ? words[++i] : null)
                    : w.StartsWith("-I", StringComparison.Ordinal) ? w[2..] : null;
                if (dir is null) continue;
                var full = Path.GetFullPath(Path.Combine(directory, dir));
                var rel = Path.GetRelativePath(_root, full).Replace('\\', '/');
                if (!rel.StartsWith("..", StringComparison.Ordinal)) dirs.Add(rel == "." ? "" : rel);
            }
            var source = Path.GetRelativePath(_root, Path.GetFullPath(Path.Combine(directory, file))).Replace('\\', '/');
            map[source] = dirs;
            union.AddRange(dirs);
        }
        map[""] = [.. union.Distinct()];
        return map;
    }

    // The local files a source includes, transitively, as paths relative to the root.
    private HashSet<string> Includes(string file, List<string> dirs, Dictionary<string, HashSet<string>> cache)
    {
        if (cache.TryGetValue(file, out var known)) return known;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        cache[file] = seen;
        var pending = new Stack<string>([file]);
        while (pending.Count > 0)
        {
            var at = pending.Pop();
            var full = Path.Combine(_root, at);
            if (!File.Exists(full)) continue;
            foreach (Match m in Include().Matches(File.ReadAllText(full)))
            {
                var name = m.Groups[1].Value;
                var here = Path.GetDirectoryName(at)?.Replace('\\', '/') ?? "";
                foreach (var candidate in new[] { here }.Concat(dirs).Select(d => d.Length == 0 ? name : $"{d}/{name}"))
                {
                    var normal = Path.GetRelativePath(_root, Path.GetFullPath(Path.Combine(_root, candidate))).Replace('\\', '/');
                    if (normal.StartsWith("..", StringComparison.Ordinal) || !File.Exists(Path.Combine(_root, normal))) continue;
                    if (seen.Add(normal)) pending.Push(normal);
                    break;
                }
            }
        }
        return seen;
    }

    private string Executable(string binary) => Path.IsPathRooted(binary) ? binary : Path.Combine(_root, binary);

    private IEnumerable<(string, string, string?)> FromJson(string binary, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<(string, string, string?)>();
        foreach (var suite in doc.RootElement.GetProperty("testsuites").EnumerateArray())
        {
            var suiteName = suite.GetProperty("name").GetString();
            foreach (var test in suite.GetProperty("testsuite").EnumerateArray())
            {
                var file = test.TryGetProperty("file", out var f) ? f.GetString() : null;
                if (file is not null && Path.IsPathRooted(file)) file = Path.GetRelativePath(_root, file).Replace('\\', '/');
                list.Add((binary, $"{suiteName}.{test.GetProperty("name").GetString()}", file));
            }
        }
        return list;
    }

    private static IEnumerable<(string, string, string?)> FromText(string binary, string stdout)
    {
        string? suite = null;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Split('#')[0].TrimEnd();
            if (line.Length == 0) continue;
            if (!line.StartsWith(' ')) suite = line.Trim();
            else if (suite is not null) yield return (binary, suite + line.Trim(), null);
        }
    }

    /// <summary>
    /// A GoogleTest failure's message: the lines after its <c>file:line: Failure</c> (<c>Failed</c>, <c>asked to fail</c>;
    /// <c>Expected equality ...</c>), joined; else its first line.
    /// </summary>
    public static string? FailureMessage(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        var at = Array.FindIndex(lines, l => l.EndsWith(": Failure", StringComparison.Ordinal));
        if (at < 0) return lines.FirstOrDefault();
        var after = lines.Skip(at + 1).TakeWhile(l => !l.StartsWith('[') && !l.EndsWith(": Failure", StringComparison.Ordinal)).Take(3).ToArray();
        return after.Length == 0 ? lines[at] : string.Join(" ", after);
    }

    [GeneratedRegex(@"^\[\s*(?<word>OK|FAILED|SKIPPED)\s*\] (?<name>\S+) \((?<ms>\d+) ms\)")]
    private static partial Regex ResultLine();

    [GeneratedRegex(@"^\s*#\s*include\s*""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex Include();
}
