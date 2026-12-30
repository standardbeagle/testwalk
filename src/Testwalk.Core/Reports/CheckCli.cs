using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Testwalk.Reports;

/// <summary>
/// The result JSON every run prints on stdout: one line naming its check and result, the shape
/// <c>worktrack check</c> and <c>testwalk</c> print, so a reader of either reads this one too.
/// </summary>
public static partial class CheckCli
{
    /// <summary>The variable a run's input file is named in; a tier's process never inherits it.</summary>
    public const string InputVariable = "TESTWALK_INPUT";

    public const string RepoVariable = "TESTWALK_REPO";

    /// <summary>The exit of a run stopped before it finished: 128 + SIGTERM, as a process the signal ended exits.</summary>
    public const int StoppedExit = 143;

    private static readonly ReportJson Json = new(new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // stdout is read by people and agents, not embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>
    /// The findings again, one plain line each on stderr after the report: a fault quotes the END of what a step printed
    /// (stdout and stderr together), and a
    /// report's measurements and disclosures can push its findings out of that end (two
    /// rewinds told the turn to fix the findings below and quoted only not-checked refusals). Readers still find the
    /// report as the last JSON line (<see cref="ReadReport"/>).
    /// </summary>
    public static IEnumerable<string> FindingLines(CheckResult result)
    {
        var findings = result switch { CheckResult.Fail f => f.Findings, CheckResult.HostBusy b => b.Findings, _ => [] };
        if (findings.IsEmpty) yield break;
        yield return $"findings ({findings.Length}):";
        foreach (var f in findings.Take(MaxFindingLines))
            yield return $"- {f.Path}: {Clip(f.Message)} (fix: {Clip(f.Fix)})";
        if (findings.Length > MaxFindingLines) yield return $"- and {findings.Length - MaxFindingLines} more in the report above";
    }

    private const int MaxFindingLines = 20;

    private static string Clip(string text) => (text.Length <= 400 ? text : text[..400] + "…").ReplaceLineEndings(" ");

    public static string Render(string check, CheckResult result) => JsonSerializer.Serialize((result switch
    {
        CheckResult.Pass p => new Report(check, "pass", Findings: null, Disclosed: p.Disclosed.IsEmpty ? null : p.Disclosed, Reason: null),
        CheckResult.Fail f => new Report(check, "fail", f.Findings, Disclosed: null, Reason: null),
        CheckResult.ReportUnreadable r => new Report(check, TestRun.ReportUnreadableResult, Findings: null, Disclosed: null, r.Reason),
        CheckResult.Unreadable u => new Report(check, "unreadable", Findings: null, Disclosed: null, u.Reason),
        CheckResult.Vacuous v => new Report(check, "vacuous", Findings: null, Disclosed: null, v.Reason),
        CheckResult.Missing m => new Report(check, "missing", Findings: null, Disclosed: null, m.Reason),
        CheckResult.Stopped s => new Report(check, "stopped", Findings: null, Disclosed: null, s.Reason),
        CheckResult.HostBusy b => new Report(check, "host_busy", b.Findings, Disclosed: null, b.Reason),
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, "not a check result"),
    }) with { Kept = result.Kept.IsEmpty ? null : result.Kept, Preexisting = result.Preexisting.IsEmpty ? null : result.Preexisting, Measured = result.Measured, Tests = result.Tests, Models = result.Models }, Json.Report);

    /// <summary>
    /// The last report <see cref="Render"/> printed in <paramref name="output"/> (one JSON line naming
    /// its check and result), as JSON; null when the output holds none.
    /// </summary>
    public static JsonObject? ReadReport(string output)
    {
        foreach (var line in output.Split('\n').Select(l => l.Trim()).Reverse())
        {
            if (!line.StartsWith('{') || !line.EndsWith('}')) continue;
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(line); }
            catch (JsonException) { continue; }
            if (parsed is JsonObject { } report && report["check"] is JsonValue && report["result"] is JsonValue) return report;
        }
        return null;
    }

    [JsonSerializable(typeof(Report))]
    private sealed partial class ReportJson : JsonSerializerContext;

    private sealed record Report(string Check, string Result, IReadOnlyList<Finding>? Findings, IReadOnlyList<Finding>? Disclosed, string? Reason)
    {
        public IReadOnlyList<string>? Kept { get; init; }

        public IReadOnlyList<Finding>? Preexisting { get; init; }

        public JsonObject? Measured { get; init; }

        public JsonObject? Tests { get; init; }

        public JsonObject? Models { get; init; }
    }
}
