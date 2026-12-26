using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Testwalk.Models;

/// <summary>
/// TLC on a hand-written TLA+ module (<c>tlc "proto/Daemon.tla"</c>), in a container as statewalk runs it: the
/// module's directory mounted read-only (so a module it extends beside it is found), TLC's state on the container's
/// own disk, no network, no capabilities, removed when TLC ends and labelled with the tman run it belongs to. The
/// jar is statewalk's cached <c>tla2tools</c>, fetched once when no run has fetched it yet.
/// </summary>
public sealed record TlcContainer(string SpecDirectory, string Module, string Config, string Image, string Workers,
    ImmutableArray<string> TlcOptions, string Jar, int MemoryMb = TlcContainer.DefaultMemoryMb)
{
    public const string DefaultImage = "eclipse-temurin:21-jre";
    public const string ToolsVersion = "1.8.0";
    public static string ToolsUrl => $"https://github.com/tlaplus/tlaplus/releases/download/v{ToolsVersion}/tla2tools.jar";

    /// <summary>
    /// What a TLC container may use, in MB: the heap gets half, so Java's own memory beside it has room. Without a limit
    /// Java takes a quarter of the machine, whatever TLC needs. Measured on models of 137,000 and 239,000 states: 324 and
    /// 804 MB with a heap of 512; what TLC cannot keep in memory it writes to its disk.
    /// </summary>
    public const int DefaultMemoryMb = 1024, LeastMemoryMb = 256;

    /// <summary><c>1536m</c> or <c>2g</c> in MB; null when it is neither, or less than Java and TLC start with.</summary>
    public static int? ReadMemory(string text)
    {
        var unit = text.Length > 0 ? char.ToLowerInvariant(text[^1]) : ' ';
        if (unit is not ('m' or 'g') || !int.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        var mb = unit == 'g' ? n * 1024L : n;
        return mb is >= LeastMemoryMb and <= int.MaxValue ? (int)mb : null;
    }

    /// <summary>The line the shell prints with the container's exit, which is TLC's own.</summary>
    public const string ExitMark = "@@testwalk-tlc-exit ";

    /// <summary>
    /// The shell every container goes through: it labels the container with the tman run it is in (<c>$TMAN_RUN_ID</c>,
    /// set by this run's tman or the one started for it), and reports TLC's exit on a line of its own and exits 0, so
    /// TLC's codes (75 among them) are never read as tman's; a non-zero exit is then tman's alone.
    /// </summary>
    public const string LabelledShell = "docker run --label \"tman.run=${TMAN_RUN_ID:-}\" \"$@\"; echo \"" + ExitMark + "$?\"";

    /// <summary>TLC's exit as the shell reported it, and the output without that line; null when the shell never got to say.</summary>
    public static (int Exit, string Output)? Reported(string output)
    {
        var at = output.LastIndexOf(ExitMark, StringComparison.Ordinal);
        if (at < 0) return null;
        var end = output.IndexOf('\n', at);
        var number = output[(at + ExitMark.Length)..(end < 0 ? output.Length : end)].Trim();
        return int.TryParse(number, out var exit) ? (exit, output.Remove(at, (end < 0 ? output.Length : end + 1) - at)) : null;
    }

    /// <summary>The node's own words that testwalk reads; every other word after the module goes to TLC.</summary>
    public static readonly ImmutableArray<string> Options = ["--config", "--image", "--workers", "--memory"];

    /// <summary>Where the jar is kept: statewalk's cache, which both tools share.</summary>
    public static string JarPath(string home) => Path.Combine(home, ".cache", "statewalk", $"tla2tools-{ToolsVersion}.jar");

    public static async Task EnsureJarAsync(string jar, CancellationToken ct)
    {
        if (File.Exists(jar)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(jar)!);
        using var http = new HttpClient();
        var bytes = await http.GetByteArrayAsync(ToolsUrl, ct);
        var part = $"{jar}.{Environment.ProcessId}.part";
        await File.WriteAllBytesAsync(part, bytes, ct);
        File.Move(part, jar, overwrite: true);
    }

    public static TlcContainer Plan(ModelCheck check, string repo, string jar)
    {
        var spec = Path.GetFullPath(check.Model, repo);
        string? config = null, image = null, workers = null;
        var memory = DefaultMemoryMb;
        var rest = ImmutableArray.CreateBuilder<string>();
        for (var i = 1; i < check.Args.Length; i++)
        {
            switch (check.Args[i])
            {
                case "--config": config = check.Args[++i]; break;
                case "--image": image = check.Args[++i]; break;
                case "--workers": workers = check.Args[++i]; break;
                case "--memory": memory = ReadMemory(check.Args[++i]) ?? throw new ArgumentException(MemoryRule(check.Args[i])); break;
                case ModelCheck.ExpectViolation: break;
                default: rest.Add(check.Args[i]); break;
            }
        }
        var module = Path.GetFileNameWithoutExtension(spec);
        var directory = Path.GetDirectoryName(spec)!;
        // A config named on the node is relative to the repository, like the module; it must sit beside the module.
        var cfg = config is null ? module + ".cfg" : Path.GetRelativePath(directory, Path.GetFullPath(config, repo));
        return new TlcContainer(directory, module, cfg, image ?? DefaultImage, workers ?? "1", rest.ToImmutable(), jar, memory);
    }

    public static string MemoryRule(string text) => $"tlc --memory takes a size like 1536m or 2g, at least {LeastMemoryMb}m, not '{text}'";

    /// <summary>The caller as <c>uid:gid</c>, on Linux; null elsewhere.</summary>
    public static string? CallerUser() => OperatingSystem.IsLinux() ? $"{geteuid()}:{getegid()}" : null;

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern uint geteuid();

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern uint getegid();

    /// <summary><c>docker run ...</c>; with a null <paramref name="label"/> the label is left for <see cref="LabelledShell"/> to add.</summary>
    public ImmutableArray<string> DockerArgv(string? label)
    {
        var argv = ImmutableArray.CreateBuilder<string>();
        argv.AddRange("docker", "run");
        if (label is not null) argv.AddRange("--label", $"tman.run={label}");
        // As the caller, never root: nothing the container writes is the caller's to be unable to remove.
        if (CallerUser() is { } user) argv.AddRange("--user", user, "-e", "HOME=/tmp");
        argv.AddRange("--rm", "--network", "none", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--memory", $"{MemoryMb}m", "--memory-swap", $"{MemoryMb}m",
            "-v", $"{SpecDirectory}:/spec:ro", "-v", $"{Jar}:/opt/tla2tools.jar:ro", "-w", "/spec",
            Image, "java", $"-Xmx{MemoryMb / 2}m", "-XX:+UseParallelGC", "-cp", "/opt/tla2tools.jar", "tlc2.TLC",
            "-workers", Workers, "-metadir", "/tmp/tlc", "-noGenerateSpecTE", "-config", Config);
        argv.AddRange(TlcOptions);
        argv.Add(Module + ".tla");
        return argv.ToImmutable();
    }
}

/// <summary>What TLC's output says: its findings with their shortest traces, a spec it refused, or a run that never happened.</summary>
public sealed record TlcVerdict(ImmutableArray<string> Findings, string? Refused, string? Fault, string Summary);

public static partial class TlcOutput
{
    private const int MaxTrace = 900;

    public static TlcVerdict Read(string output, int exitCode)
    {
        var lines = output.Replace("\r", "").Split('\n');
        var findings = new List<string>();
        string? current = null;
        var trace = new StringBuilder();
        var states = 0;
        void Close()
        {
            if (current is null) return;
            var path = trace.Length > MaxTrace ? trace.ToString(0, MaxTrace) + "…" : trace.ToString();
            findings.Add(states == 0 ? current : $"{current}, shortest trace of {states} states: {path.TrimEnd(' ', ';')}");
            current = null;
            trace.Clear();
            states = 0;
        }
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (Finding().Match(line) is { Success: true } m)
            {
                Close();
                current = m.Groups["what"].Value.TrimEnd('.') switch
                {
                    var w when w.StartsWith("Deadlock", StringComparison.Ordinal) => "deadlock reached",
                    var w => char.ToLowerInvariant(w[0]) + w[1..],
                };
                continue;
            }
            if (current is null) continue;
            if (StateHeader().Match(line) is { Success: true } h)
            {
                states++;
                var action = h.Groups["action"].Value;
                var name = ActionName().Match(action) is { Success: true } a ? a.Groups[1].Value : action;
                trace.Append($"{h.Groups["n"].Value}. {name}:");
                continue;
            }
            if (Assignment().Match(line) is { Success: true } v && states > 0)
            {
                trace.Append($" {v.Groups[1].Value}={v.Groups[2].Value.Trim()}");
                continue;
            }
            if (line.Length == 0 && trace.Length > 0 && trace[^1] != ' ') trace.Append("; ");
            if (line.Contains("states generated", StringComparison.Ordinal)) Close();
        }
        Close();
        var distinct = Distinct().Match(output) is { Success: true } d ? d.Groups[1].Value.Replace(",", "") : null;
        var summary = distinct is null ? "TLC found no error" : $"{distinct} distinct states, no error";
        if (findings.Count > 0) return new TlcVerdict([.. findings], null, null, summary);
        if (exitCode == 0 && output.Contains("No error has been found", StringComparison.Ordinal)) return new([], null, null, summary);
        // docker could not run the container (125), or the command in it (126, 127); or TLC never started.
        if (exitCode is 125 or 126 or 127 || !output.Contains("TLC2 Version", StringComparison.Ordinal))
            return new([], null, Excerpt(output), summary);
        // The heap was full, or the container was killed at its limit: neither says anything about the spec.
        if (exitCode == 137 || OutOfMemory().IsMatch(output))
            return new([], null, $"TLC ran out of memory: give the node more with --memory (default {TlcContainer.DefaultMemoryMb}m)", summary);
        if (Refusal().Match(output) is { Success: true } r) return new([], r.Value.Trim(), null, summary);
        if (lines.FirstOrDefault(l => l.StartsWith("Error:", StringComparison.Ordinal)) is { } error) return new([], error, null, summary);
        return new([], null, $"TLC exited {exitCode} without a verdict: {Excerpt(output)}", summary);
    }

    private static string Excerpt(string output) => output.Length <= 600 ? output.Trim() : "…" + output[^600..].Trim();

    // TLC names one violated temporal property in the singular ("Temporal property P was violated.", tla2tools 1.8)
    // and several in the plural ("Temporal properties were violated.").
    [GeneratedRegex(@"^Error: (?<what>(?:Invariant|Action property|Assumption) .*|Deadlock reached.*|Temporal propert(?:y \S+ was|ies were) violated.*)$")]
    private static partial Regex Finding();

    [GeneratedRegex("ran out of memory|OutOfMemoryError", RegexOptions.IgnoreCase)]
    private static partial Regex OutOfMemory();

    [GeneratedRegex(@"^State (?<n>\d+): (?<action>.*)$")]
    private static partial Regex StateHeader();

    [GeneratedRegex(@"^<(\w+)")]
    private static partial Regex ActionName();

    [GeneratedRegex(@"^(?:/\\ )?(\w+) = (.*)$")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"[\d,]+ states generated, ([\d,]+) distinct states found")]
    private static partial Regex Distinct();

    [GeneratedRegex(@"\*\*\*Parse Error\*\*\*.*|Semantic error[^\n]*|Parsing or semantic analysis failed[^\n]*|Unknown operator[^\n]*")]
    private static partial Regex Refusal();
}

/// <summary><c>kw verify --json</c>'s report, read for a line: what held, and the shortest op sequence that broke a claim.</summary>
public static class KwVerify
{
    public static string Summary(JsonElement report)
    {
        var claims = report.TryGetProperty("claims", out var c) && c.ValueKind == JsonValueKind.Array ? c.GetArrayLength() : 0;
        return $"{Number(report, "distinct")} distinct states, {claims} claim{(claims == 1 ? "" : "s")} hold"
            + (report.TryGetProperty("deadlock_checked", out var dc) && dc.ValueKind == JsonValueKind.True ? ", no deadlock" : "");
    }

    public static string Failure(JsonElement report)
    {
        var parts = new List<string>();
        var refutes = report.TryGetProperty("refutes", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        if (refutes is not null)
        {
            var path = report.TryGetProperty("bug_path", out var p) && p.ValueKind == JsonValueKind.Array
                ? string.Join("; ", p.EnumerateArray().Select((s, i) => i == 0 && Str(s, "op") is null ? "0. <init>" : Step(i, s)))
                : "";
            parts.Add(refutes == "deadlock" ? $"a deadlock is reachable: {path}" : $"claim {refutes} is broken: {path}");
        }
        if (report.TryGetProperty("claims", out var claims) && claims.ValueKind == JsonValueKind.Array)
            foreach (var claim in claims.EnumerateArray())
                if (claim.TryGetProperty("checked", out var ch) && ch.ValueKind == JsonValueKind.False && !(claim.TryGetProperty("assumed", out var a) && a.ValueKind == JsonValueKind.True))
                    parts.Add($"claim {Str(claim, "name")} went unchecked: {Str(claim, "detail")}");
        return parts.Count == 0 ? "kw verify did not hold" : string.Join("; ", parts);
    }

    private static string Step(int i, JsonElement s) =>
        $"{i}. {Str(s, "op") ?? "<init>"}{(Str(s, "actor") is { } a ? $" by {a}" : "")}{(Str(s, "record") is { } r ? $" on {r}" : "")}";

    private static string Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "?";

    internal static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// <c>kw diff --json</c>, read as a land-time check: a summary of the deploy window, the exposure, authorization and
/// MCP changes, and the edit's migration; it fails only on what the node's <c>--fail-on</c> names.
/// </summary>
public static class KwDiff
{
    public static readonly ImmutableArray<string> FailOn = ["requires-drain", "destructive-gated", "exposure", "authorization", "mcp-breaking"];
    private static readonly string[] Windows = ["safe-rolling", "requires-drain", "destructive-gated"];

    /// <summary>The node's words with testwalk's own (<c>--fail-on X</c>) taken out, for kw.</summary>
    public static ImmutableArray<string> WithoutTestwalkFlags(ImmutableArray<string> words)
    {
        var kept = ImmutableArray.CreateBuilder<string>();
        for (var i = 0; i < words.Length; i++)
        {
            if (words[i] == "--fail-on") i++;
            else kept.Add(words[i]);
        }
        return kept.ToImmutable();
    }

    public static ImmutableArray<string> FailOnOf(ImmutableArray<string> words) =>
        [.. words.Select((w, i) => (w, i)).Where(p => p.w == "--fail-on" && p.i + 1 < words.Length).Select(p => words[p.i + 1])];

    public static string Summary(JsonElement report)
    {
        var parts = new List<string> { $"deploy window {Window(report) ?? "?"}" };
        void Count(string property, string what)
        {
            if (report.TryGetProperty(property, out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > 0)
                parts.Add($"{a.GetArrayLength()} {what}");
        }
        Count("entities_added", "entities added");
        Count("entities_removed", "entities removed");
        Count("field_changes", "field changes");
        Count("exposure_changes", "exposure changes");
        Count("authorization_risks", "authorization risk changes");
        Count("concurrency_risks", "concurrency risks");
        var breaking = BreakingMcp(report);
        if (breaking > 0) parts.Add($"{breaking} breaking MCP changes");
        return string.Join(", ", parts);
    }

    /// <summary>The first thing the node fails on that the report shows, or null.</summary>
    public static string? Breach(JsonElement report, ImmutableArray<string> words)
    {
        foreach (var limit in FailOnOf(words))
        {
            switch (limit)
            {
                case "requires-drain" or "destructive-gated":
                    if (Window(report) is { } w && Array.IndexOf(Windows, w) >= Array.IndexOf(Windows, limit))
                        return $"the deploy window is {w}, which --fail-on {limit} refuses";
                    break;
                case "exposure":
                    if (report.TryGetProperty("exposure_changes", out var e) && e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0)
                        return $"{e.GetArrayLength()} views changed what they expose: "
                            + string.Join(", ", e.EnumerateArray().Select(x => $"{KwVerify.Str(x, "view")} {KwVerify.Str(x, "change")}"));
                    break;
                case "authorization":
                    if (report.TryGetProperty("authorization_risks", out var a) && a.ValueKind == JsonValueKind.Array
                        && a.EnumerateArray().Count(x => KwVerify.Str(x, "status") is "new" or "changed") is > 0 and var n)
                        return $"{n} authorization risks are new or changed";
                    break;
                case "mcp-breaking":
                    if (BreakingMcp(report) is > 0 and var b) return $"{b} MCP surface changes are breaking";
                    break;
            }
        }
        return null;
    }

    private static string? Window(JsonElement report) =>
        report.TryGetProperty("deploy_window", out var d) && d.ValueKind == JsonValueKind.Object ? KwVerify.Str(d, "classification") : null;

    private static int BreakingMcp(JsonElement report) =>
        report.TryGetProperty("mcp_surface_changes", out var m) && m.ValueKind == JsonValueKind.Array
            ? m.EnumerateArray().Count(x => KwVerify.Str(x, "severity") == "breaking")
            : 0;
}
