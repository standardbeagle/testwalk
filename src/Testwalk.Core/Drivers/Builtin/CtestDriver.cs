using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Testwalk.Reports;

namespace Testwalk.Drivers.Builtin;

/// <summary>
/// CTest: <c>ctest --show-only=json-v1</c> to list, <c>ctest -R '^(a|b)$'</c> to run, each result read from
/// ctest's progress lines as it prints them (<c>1/3 Test #1: name ....   Passed    0.01 sec</c>) with the
/// test's own output (<c>--output-on-failure</c>) kept as its failure's output. No graph: a CTest test names
/// a command, not sources (pair it with the gtest driver, or a module map, for that). Arguments: the build
/// directory (default <c>build</c>), then any further ctest flags. A test id is its CTest name. A test that ThreadSanitizer
/// failed says its races; ctest prints no output of a test that passed, so a race that does not change its program's exit is not seen.
/// </summary>
public sealed partial class CtestDriver : IBuiltinDriver
{
    private string _root = ".";
    private string _build = "build";
    private ImmutableArray<string> _flags = [];

    public string Name => "ctest";

    public bool HasGraph => false;

    public Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct)
    {
        _root = root;
        if (!args.IsEmpty)
        {
            _build = args[0];
            _flags = args[1..];
        }
        return Task.CompletedTask;
    }

    public async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct)
    {
        var output = await ToolProcess.OutputAsync(["ctest", "--test-dir", _build, "--show-only=json-v1", .. _flags], _root, ct);
        using var doc = JsonDocument.Parse(output);
        return Listed(doc.RootElement, _root);
    }

    /// <summary>The tests of ctest's <c>json-v1</c> listing, each name once.</summary>
    public static ImmutableArray<DriverTest> Listed(JsonElement listing, string root)
    {
        var tests = ImmutableArray.CreateBuilder<DriverTest>();
        var at = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var test in listing.GetProperty("tests").EnumerateArray())
        {
            var name = test.GetProperty("name").GetString()!;
            // CTest takes one name from two directories, and gtest names a parameterised case by its parameter's
            // printout, which two parameters can share. A name is one test here: `-R ^name$` runs every test it
            // names, and the worst of their results is its result. The first pass of such a name proves nothing yet.
            if (at.TryGetValue(name, out var listed))
            {
                tests[listed] = tests[listed] with { Repeats = true };
                continue;
            }
            at[name] = tests.Count;
            string? file = null;
            if (test.TryGetProperty("backtrace", out _) && listing.TryGetProperty("backtraceGraph", out var graph)
                && graph.TryGetProperty("files", out var files) && files.GetArrayLength() > 0)
            {
                // The CMakeLists that declared it: the nearest source testwalk can name for a CTest test.
                var node = graph.GetProperty("nodes")[test.GetProperty("backtrace").GetInt32()];
                var f = files[node.GetProperty("file").GetInt32()].GetString();
                if (f is not null) file = Path.IsPathRooted(f) ? Path.GetRelativePath(root, f).Replace('\\', '/') : f;
            }
            tests.Add(new DriverTest(name, name, file));
        }
        return tests.ToImmutable();
    }

    public async Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct)
    {
        // One ctest per run of names whose -R pattern CMake's regex compiles: it refuses one past some 36 to 76 kB
        // ("RegularExpression::compile(): Expression too big.", lci-cpp's 2,932 names) and then runs no test.
        var worst = 0;
        foreach (var chunk in ToolProcess.Chunks(ids, id => Regex.Escape(id).Length + 1, PatternBudget))
            worst = Math.Max(worst, await RunChunkAsync(chunk, emit, ct));
        return (worst, null);
    }

    /// <summary>The bytes of one -R pattern, under the size CMake's regular expressions compile (35,864 did, 76,125 did not).</summary>
    public const int PatternBudget = 30_000;

    private async Task<int> RunChunkAsync(ImmutableArray<string> ids, Func<DriverEvent, Task> emit, CancellationToken ct)
    {
        if (ids.IsEmpty) return 0;
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        // A name may hold spaces, so a progress line's name is found among the names asked for, longest first.
        var byFirstWord = ids.GroupBy(i => i.Split(' ')[0], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.Length).ToArray(), StringComparer.Ordinal);
        var reported = new Dictionary<string, DriverOutcome>(StringComparer.Ordinal);
        string? pending = null;
        DriverOutcome pendingOutcome = DriverOutcome.Pass;
        double pendingSeconds = 0;
        string? pendingStatus = null;
        var output = new StringBuilder();

        async Task Flush()
        {
            if (pending is null) return;
            var text = output.ToString().Trim();
            var races = RaceReports.Read(text);
            await emit(new DriverEvent(pending, pendingOutcome, pendingSeconds,
                pendingOutcome == DriverOutcome.Fail
                    ? $"{pendingStatus}{((races.IsEmpty ? GtestDriver.FailureMessage(text) : RaceEvents.Message(races)) is { } why ? ": " + why : "")}" : null,
                pendingOutcome == DriverOutcome.Fail ? text : null,
                ["ctest", "--test-dir", _build, "-R", $"^{Regex.Escape(pending)}$", "--output-on-failure"], Final: pendingOutcome == DriverOutcome.Fail && !races.IsEmpty));
            pending = null;
            output.Clear();
        }

        var regex = $"^({string.Join('|', ids.Select(Regex.Escape))})$";
        var result = await ToolProcess.RunAsync(["ctest", "--test-dir", _build, "-R", regex, "--output-on-failure", "--no-tests=ignore", .. _flags], _root,
            async line =>
            {
                var m = Progress().Match(line);
                if (m.Success && NameOf(m.Groups["rest"].Value, byFirstWord) is { } name)
                {
                    await Flush();
                    var status = m.Groups["rest"].Value[name.Length..].TrimStart(' ', '.').Trim();
                    var outcome = status.StartsWith("Passed", StringComparison.Ordinal) ? DriverOutcome.Pass
                        : status.Contains("Not Run", StringComparison.Ordinal) || status.Contains("Disabled", StringComparison.Ordinal) || status.Contains("Skipped", StringComparison.Ordinal)
                            ? DriverOutcome.Skip : DriverOutcome.Fail;
                    // A name told already (two tests under one name) is told again only when this result is worse: a
                    // later event for a test replaces the earlier one.
                    if (reported.TryGetValue(name, out var before) && (before == DriverOutcome.Fail || outcome != DriverOutcome.Fail)) return;
                    reported[name] = outcome;
                    pending = name;
                    pendingStatus = status;
                    pendingOutcome = outcome;
                    pendingSeconds = double.Parse(m.Groups["sec"].Value, CultureInfo.InvariantCulture);
                    // A pass is told at once; a failure waits for the output ctest prints after its line.
                    if (pendingOutcome != DriverOutcome.Fail) await Flush();
                    return;
                }
                if (StartLine().IsMatch(line) || line.StartsWith("100% tests passed", StringComparison.Ordinal) || TestsPassed().IsMatch(line))
                {
                    await Flush();
                    return;
                }
                if (pending is not null) output.AppendLine(line);
            }, ct);
        await Flush();
        // ctest exits 0 having run nothing when its pattern does not compile: the driver's fault, never the tests'.
        if (result.Printed.Contains("RegularExpression::compile()", StringComparison.Ordinal))
            throw new InvalidOperationException($"ctest refused the -R pattern for {ids.Length} tests: {ToolProcess.Tail(result.Printed)}");
        foreach (var id in ids.Where(i => !reported.ContainsKey(i)))
            await emit(new DriverEvent(id, DriverOutcome.Fail, null, $"ctest exited {result.ExitCode} without reporting {id}", ToolProcess.Tail(result.Printed), []));
        return result.ExitCode;
    }

    public Task<ImmutableArray<string>> GraphAsync(ImmutableArray<string> changed, CancellationToken ct) => Task.FromResult(ImmutableArray<string>.Empty);

    // The name, its dots, its status: `rest` holds all three, since a name may hold spaces (NameOf).
    [GeneratedRegex(@"^\s*\d+/\d+ Test\s+#\d+: (?<rest>.+?)\s+(?<sec>[0-9.]+) sec")]
    private static partial Regex Progress();

    /// <summary>The longest name asked for that <paramref name="rest"/> starts with, followed by a space or nothing.</summary>
    private static string? NameOf(string rest, Dictionary<string, string[]> byFirstWord) =>
        byFirstWord.TryGetValue(rest.Split(' ')[0], out var names)
            ? names.FirstOrDefault(n => rest.StartsWith(n, StringComparison.Ordinal) && (rest.Length == n.Length || rest[n.Length] == ' '))
            : null;

    [GeneratedRegex(@"^\s*Start\s+\d+: ")]
    private static partial Regex StartLine();

    [GeneratedRegex(@"^\d+% tests passed")]
    private static partial Regex TestsPassed();
}
