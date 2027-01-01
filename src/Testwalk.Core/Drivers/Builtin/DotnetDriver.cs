using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Testwalk.Reports;

namespace Testwalk.Drivers.Builtin;

/// <summary>
/// .NET tests through <c>dotnet test</c>, on Microsoft.Testing.Platform (xUnit v3 and the like, chosen by the
/// repository's <c>global.json</c> <c>test.runner</c>) or on VSTest: <c>--list-tests</c> to list (which builds),
/// then <c>--no-build</c> runs filtered to the batch (<c>--filter-method</c>, or VSTest's
/// <c>--filter FullyQualifiedName=</c>; by class for a long batch), each result read from dotnet test's own per-test lines as they come
/// (<c>--output detailed</c>, or the console logger at normal verbosity). The graph is the namespace graph of the
/// repository's C#: a changed file's namespaces reach the test namespaces nearest them. Arguments: the test
/// project (a .csproj, its directory, or a solution), then any further <c>dotnet test</c> flags. A test id is its
/// display name (<c>Namespace.Class.Method</c>).
/// </summary>
public sealed partial class DotnetDriver : IBuiltinDriver
{
    // Past this many tests a batch is filtered by its classes: a command line has a limit, and a class is never split across batches.
    private const int MaxByMethod = 400;

    private string _root = ".";
    private string _target = ".";
    private ImmutableArray<string> _flags = [];
    private bool _platform;
    private ImmutableArray<DriverTest> _listed = [];

    public string Name => "dotnet";

    public bool HasGraph => true;

    // A run needs only hello's target and runner: a fresh driver runs a batch alone, several at once.
    public bool Parallel => true;

    private string? _void;

    public string? TakeVoid()
    {
        var reason = _void;
        _void = null;
        return reason;
    }

    public Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct)
    {
        _root = root;
        if (args.IsEmpty) throw new InvalidOperationException("the dotnet driver takes the test project (or solution) to run");
        _target = args[0];
        _flags = args[1..];
        _platform = UsesTestingPlatform(Path.GetFullPath(Path.Combine(root, _target)), root);
        return Task.CompletedTask;
    }

    public async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct)
    {
        var output = await ToolProcess.OutputAsync(["dotnet", "test", .. Target(), "--list-tests", .. _flags], _root, ct);
        var names = new List<string>();
        var listing = !_platform ? false : true;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!_platform && line.Contains("The following Tests are available:", StringComparison.Ordinal))
            {
                listing = true;
                continue;
            }
            if (!listing || !line.StartsWith("  ", StringComparison.Ordinal)) continue;
            var name = line.Trim();
            if (name.Length > 0 && !name.StartsWith("Discover", StringComparison.Ordinal)) names.Add(name);
        }
        var files = await ClassFilesAsync(ct);
        _listed = [.. names.GroupBy(n => n, StringComparer.Ordinal).Select(n => new DriverTest(n.Key, n.Key, FileOf(n.Key, files), SuiteOf(n.Key), SuiteOf(n.Key), n.Count() > 1))];
        return _listed;
    }

    public async Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct)
    {
        if (ids.IsEmpty) return (0, null);
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var listed = _listed.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        string? pending = null;
        var outcome = DriverOutcome.Pass;
        double? seconds = null;
        var detail = new StringBuilder();
        // A theory whose cases are known only when it runs is listed by its method's name and printed case by case: a
        // failed case fails it at once, and it has passed only when the run has ended, not cut short.
        var cases = new Dictionary<string, DriverEvent>(StringComparer.Ordinal);
        var cutShort = false;
        var inName = false;
        // The test platform's result, its arguments and message as the test wrote them, up to the "  from <assembly>" line.
        var inResult = false;

        async Task Flush()
        {
            if (pending is null) return;
            var text = detail.ToString().Trim();
            var message = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && l != "Error Message:");
            await emit(new DriverEvent(pending, outcome, seconds, outcome == DriverOutcome.Fail ? message : null,
                outcome == DriverOutcome.Fail ? text : null, Repro(pending)));
            pending = null;
            detail.Clear();
        }

        var filter = BatchFilter(ids, _platform);
        var noBuild = _flags.Contains("--no-build") ? [] : new[] { "--no-build" };
        ImmutableArray<string> output = _platform ? ["--output", "detailed", "--no-progress"] : ["--logger", "console;verbosity=normal"];
        var result = await ToolProcess.RunAsync(["dotnet", "test", .. Target(), .. noBuild, .. output, .. _flags, .. filter], _root, async line =>
        {
            var m = _platform ? PlatformResult().Match(line) : VstestMatch(line, name => !reported.Contains(name) && (wanted.Contains(name) || listed.Contains(name)));
            if (m.Success)
            {
                inResult = _platform;
                await Flush();
                inName = false;
                var name = m.Groups["name"].Value.Trim();
                var id = wanted.Contains(name) ? name : MethodOf(name);
                if (!wanted.Contains(id) || (id != name && reported.Contains(id))) return;
                outcome = m.Groups["word"].Value.ToLowerInvariant() switch { "passed" => DriverOutcome.Pass, "skipped" => DriverOutcome.Skip, _ => DriverOutcome.Fail };
                seconds = Seconds(m.Groups["time"].Value);
                if (id != name && outcome != DriverOutcome.Fail)
                {
                    var before = cases.GetValueOrDefault(id);
                    cases[id] = new DriverEvent(id, before?.Outcome == DriverOutcome.Pass ? DriverOutcome.Pass : outcome,
                        (before?.Seconds ?? 0) + (seconds ?? 0), null, null, Repro(id));
                    return;
                }
                pending = id;
                inName = id != name && seconds is null;
                reported.Add(id);
                if (outcome != DriverOutcome.Fail) await Flush();
                return;
            }
            inResult &= !line.StartsWith("  from ", StringComparison.Ordinal);
            cutShort |= _platform && !inResult && PlatformCutShort().IsMatch(line);
            if (pending is null) return;
            if (inName)
            {
                // An argument's line break: the name runs on to the line with the duration.
                inName = !NameEnd().IsMatch(line);
                return;
            }
            if (!_platform)
            {
                switch (VstestDetail(line))
                {
                    case DetailLine.Keep: detail.AppendLine(line); break;
                    case DetailLine.End: await Flush(); break;
                }
                return;
            }
            // Microsoft.Testing.Platform indents every line of a failure; anything else ends it.
            if (line.StartsWith("  ", StringComparison.Ordinal) && !line.TrimStart().StartsWith("from ", StringComparison.Ordinal)) detail.AppendLine(line);
            else if (!line.StartsWith("  ", StringComparison.Ordinal)) await Flush();
        }, ct);
        await Flush();
        // Killed from outside (the OOM killer, a memory limit): what it did not report never ran, which is not a failure.
        if (ToolProcess.KilledFromOutside(result.ExitCode) && ids.Any(i => !reported.Contains(i)))
        {
            _void = $"dotnet test was killed (exit {result.ExitCode}, SIGKILL: the OOM killer or a memory limit) before it reported {ids.Count(i => !reported.Contains(i))} tests";
            return (result.ExitCode, null);
        }
        // Exit 0, 2 (failed tests) and 8 (no tests) end a whole run; 1 is VSTest's for failed tests and for a run cut short,
        // and the test platform's for a solution whose projects ended differently.
        cutShort |= !_platform && VstestCutShort().IsMatch(result.Stderr);
        if (result.ExitCode is 0 or 2 or 8 || (result.ExitCode == 1 && !cutShort))
            foreach (var passed in cases.Values.Where(c => reported.Add(c.Test))) await emit(passed);
        foreach (var id in ids.Where(i => !reported.Contains(i)))
            await emit(new DriverEvent(id, DriverOutcome.Fail, null, $"dotnet test exited {result.ExitCode} without reporting this test", ToolProcess.Tail(result.Printed), Repro(id)));
        return (result.ExitCode, null);
    }

    public async Task<ImmutableArray<string>> GraphAsync(ImmutableArray<string> changed, CancellationToken ct)
    {
        var code = changed.Where(c => c.EndsWith(".cs", StringComparison.Ordinal)).ToArray();
        if (code.Length == 0) return [];
        var files = await TrackedCodeAsync(ct);
        var graph = NamespaceGraph.Read(files.Select(f => (f, File.Exists(Path.Combine(_root, f)) ? File.ReadAllText(Path.Combine(_root, f)) : "")));
        var testNamespaces = _listed.Select(t => NamespaceOf(t.Id)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var reached = graph.NearestTests(code.SelectMany(graph.Owning), testNamespaces.Contains);
        return [.. _listed.Where(t => NamespaceOf(t.Id) is { } ns && reached.Contains(ns)).Select(t => t.Id)];
    }

    private ImmutableArray<string> Target()
    {
        var full = Path.Combine(_root, _target);
        var isSolution = _target.EndsWith(".sln", StringComparison.Ordinal) || _target.EndsWith(".slnx", StringComparison.Ordinal);
        if (!_platform) return [_target];
        return isSolution ? ["--solution", _target] : ["--project", _target];
    }

    /// <summary>
    /// What keeps <c>dotnet test</c> to a batch: its methods, or, for a long one, its classes. The results of a test it runs beyond the batch are
    /// ignored, so nothing (the whole suite) is right as well, only slow: it is the answer when a test has a name of its own, which says no class,
    /// and when even the classes do not fit a command line.
    /// </summary>
    internal static ImmutableArray<string> BatchFilter(ImmutableArray<string> ids, bool platform)
    {
        if (ids.Length <= MaxByMethod) return Filter(ids, platform);
        var classes = ids.Select(SuiteOf).Distinct(StringComparer.Ordinal).ToArray();
        if (!classes.All(c => c is not null && ClassName().IsMatch(c))) return [];
        ImmutableArray<string> filter = platform
            ? [.. classes.SelectMany(c => new[] { "--filter-class", c! })]
            : ["--filter", string.Join('|', classes.Select(c => $"FullyQualifiedName~{c}."))];
        return filter.Sum(f => f.Length + 1) <= ToolProcess.ArgumentBudget ? filter : [];
    }

    private static ImmutableArray<string> Filter(ImmutableArray<string> ids, bool platform) => platform
        ? [.. ids.Select(MethodOf).Distinct(StringComparer.Ordinal).SelectMany(m => new[] { "--filter-method", m })]
        : ["--filter", string.Join('|', ids.Select(MethodOf).Distinct(StringComparer.Ordinal).Select(m => $"FullyQualifiedName={m}"))];

    private ImmutableArray<string> Repro(string id) => ["dotnet", "test", .. Target(), .. Filter([id], _platform)];

    // A theory's display name carries its arguments, and a generic one's their types ("Holds<Int32>(x: 1)"): the method is the name before them.
    internal static string MethodOf(string id)
    {
        var name = id.IndexOf('(') is var paren and > 0 ? id[..paren] : id;
        return name.EndsWith('>') && name.IndexOf('<') is var types and > 0 ? name[..types] : name;
    }

    private static string? SuiteOf(string id) => MethodOf(id) is var m && m.LastIndexOf('.') is var dot and > 0 ? m[..dot] : null;

    private static string? NamespaceOf(string id) => SuiteOf(id) is { } suite && suite.LastIndexOf('.') is var dot and > 0 ? suite[..dot] : null;

    private static string? FileOf(string id, Dictionary<string, string> files) =>
        SuiteOf(id) is { } suite && files.TryGetValue(suite[(suite.LastIndexOf('.') + 1)..], out var file) ? file : null;

    // Each test class's file: the tracked .cs under the project that declares `class <Name>`.
    private async Task<Dictionary<string, string>> ClassFilesAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var directory = Directory.Exists(Path.Combine(_root, _target)) ? _target : Path.GetDirectoryName(_target) ?? "";
        foreach (var file in await TrackedCodeAsync(ct, directory))
        {
            var full = Path.Combine(_root, file);
            if (!File.Exists(full)) continue;
            foreach (Match m in ClassDeclaration().Matches(File.ReadAllText(full))) map.TryAdd(m.Groups[1].Value, file);
        }
        return map;
    }

    // The C# git sees (tracked, or untracked and not ignored). Outside git, the project's own directory, less its build output.
    private async Task<string[]> TrackedCodeAsync(CancellationToken ct, string under = "")
    {
        try
        {
            var output = await ToolProcess.OutputAsync(["git", "ls-files", "--cached", "--others", "--exclude-standard", "--", under.Length == 0 ? "*.cs" : $"{under}/*.cs"], _root, ct);
            return [.. ToolProcess.Lines(output)];
        }
        catch (InvalidOperationException)
        {
            var directory = Path.Combine(_root, under);
            if (!Directory.Exists(directory)) return [];
            return [.. Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/'))
                .Where(f => !f.Split('/').Any(part => part is "bin" or "obj" or "node_modules" or ".git"))];
        }
    }

    /// <summary>Whether the nearest global.json from <paramref name="target"/> up to <paramref name="root"/> sets test.runner to Microsoft.Testing.Platform.</summary>
    public static bool UsesTestingPlatform(string target, string root)
    {
        var start = Directory.Exists(target) ? target : Path.GetDirectoryName(target) ?? root;
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "global.json");
            if (File.Exists(file))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    return doc.RootElement.TryGetProperty("test", out var test) && test.TryGetProperty("runner", out var runner)
                        && runner.GetString() == "Microsoft.Testing.Platform";
                }
                catch (JsonException)
                {
                    return false;
                }
            }
            if (Path.GetFullPath(dir.FullName) == Path.GetFullPath(root)) break;
        }
        return false;
    }

    /// <summary>A duration as dotnet test prints it: <c>7ms</c>, <c>1s 234ms</c>, <c>2m 3s</c>, or VSTest's <c>12 ms</c>, <c>&lt; 1 ms</c>.</summary>
    public static double? Seconds(string text)
    {
        double total = 0;
        var any = false;
        foreach (Match m in DurationPart().Matches(text))
        {
            any = true;
            var value = double.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            total += m.Groups["u"].Value switch { "ms" => value / 1000, "s" => value, "m" => value * 60, "h" => value * 3600, _ => 0 };
        }
        return any ? total : null;
    }

    [GeneratedRegex(@"^[\w.+`]+$")]
    private static partial Regex ClassName();

    // A skipped test's line carries no time; a theory's name carries its arguments in parentheses, so the time is
    // only a parenthesised duration at the end.
    [GeneratedRegex(@"^(?<word>passed|failed|skipped) (?<name>.+?)(?: \((?<time>[\d.]+\s*(?:ms|s|m|h)(?:\s+[\d.]+\s*(?:ms|s|m|h))*)\))?\s*$")]
    private static partial Regex PlatformResult();

    /// <summary>
    /// A VSTest console result: the duration is the LAST bracket on the line, so a name holding an unclosed " ["
    /// (xUnit cuts a long theory name: <c>Foo(x: [10"···)</c>) stays whole.
    /// </summary>
    [GeneratedRegex(@"^\s+(?<word>Passed|Failed|Skipped) (?<name>.+) \[(?<time>(?:<\s*)?\d[\d.,]*\s*(?:ms|s|m|h)(?:\s+\d[\d.,]*\s*(?:ms|s|m|h))*)\]\s*$")]
    private static partial Regex VstestResult();

    /// <summary>A VSTest console line's outcome word, test name and duration text; null when the line is no result.</summary>
    public static (string Word, string Name, string Time)? VstestLine(string line, Func<string, bool>? known = null) =>
        VstestMatch(line, known ?? (_ => false)) is { Success: true } m ? (m.Groups["word"].Value, m.Groups["name"].Value.Trim(), m.Groups["time"].Value) : null;

    // VSTest leaves the duration out when it is zero. Such a line reads like a message's own text ("  Failed to connect"),
    // so it is a result only when it names a test still awaited: never the failed one whose message is being read. Such a
    // name may end in brackets of its own, so it is tried before the duration. A theory's case is known by its method; an
    // argument's line break cuts its line before the duration.
    private static Match VstestMatch(string line, Func<string, bool> known)
    {
        var bare = VstestBareResult().Match(line);
        if (bare.Success && known(bare.Groups["name"].Value)) return bare;
        var timed = VstestResult().Match(line);
        return !timed.Success && bare.Success && known(MethodOf(bare.Groups["name"].Value)) ? bare : timed;
    }

    [GeneratedRegex(@"^  (?<word>Passed|Failed|Skipped) (?<name>.+?)\s*$")]
    private static partial Regex VstestBareResult();

    // The duration that ends a result line's name, or the line after a VSTest name without one.
    [GeneratedRegex(@"[\[(](?:<\s*)?\d[\d.,]*\s*(?:ms|s|m|h)(?:\s+\d[\d.,]*\s*(?:ms|s|m|h))*[\])]\s*$|^  Error Message:")]
    private static partial Regex NameEnd();

    // The test host died, or was stopped, with tests still to run. VSTest says so on stderr; a failure's message is on stdout.
    [GeneratedRegex(@"^Test Run (?:Aborted|Canceled)\b", RegexOptions.Multiline)]
    private static partial Regex VstestCutShort();

    // The same: an assembly's exit code other than passed (0), failed tests (2) or no tests (8).
    [GeneratedRegex(@"^Exit code: (?!(?:0|2|8)\s*$)")]
    private static partial Regex PlatformCutShort();

    /// <summary>What a console line after a failed VSTest result is to that failure.</summary>
    public enum DetailLine { Keep, Skip, End }

    /// <summary>
    /// VSTest indents only the first line of a message or a stack trace and prints the rest as the test wrote them
    /// (xUnit's <c>Expected:</c> and <c>Actual:</c> at column 0), so a failure runs to the next result, to its captured
    /// output or to the run's summary. The xUnit runner's own progress lines can come in between.
    /// </summary>
    public static DetailLine VstestDetail(string line) =>
        line.StartsWith("[xUnit.net ", StringComparison.Ordinal) ? DetailLine.Skip
        : VstestDetailEnd().IsMatch(line) ? DetailLine.End
        : DetailLine.Keep;

    [GeneratedRegex(@"^(?:  (?:Standard Output|Standard Error|Debug Traces|Additional Information) Messages:|Test Run (?:Successful|Failed|Aborted|Canceled)\b|The active test run was aborted|Total tests: |Test run for |Results File: |Attachments:)")]
    private static partial Regex VstestDetailEnd();

    [GeneratedRegex(@"(?<n>\d+(?:\.\d+)?)\s*(?<u>ms|s|m|h)\b")]
    private static partial Regex DurationPart();

    [GeneratedRegex(@"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex ClassDeclaration();
}
