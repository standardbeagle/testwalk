using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Testwalk.Drivers;

/// <summary>
/// The driver protocol, version 1: JSON lines on a driver's stdin (requests) and stdout (replies).
/// Every request carries an <c>id</c>; every reply to it carries the same <c>id</c>. A driver writes
/// nothing else on stdout (its own diagnostics go to stderr, which testwalk keeps as the tier's output).
/// <list type="bullet">
/// <item><c>hello {protocol, root, args}</c> → <c>hello {driver, version, protocol, capabilities}</c></item>
/// <item><c>list</c> → <c>list {tests: [{id, name, file, suite, group, splits, repeats, inputs}]}</c></item>
/// <item><c>run {ids, reports}</c> → any number of <c>event {test, outcome, seconds, message, output, repro}</c>, then <c>done {exitCode, output, void}</c></item>
/// <item><c>graph {changed}</c> → <c>graph {related}</c>: the tests the changed files reach</item>
/// <item><c>bye</c> → no reply; the driver exits</item>
/// </list>
/// Any request may be answered <c>error {message}</c>, and one the driver does not know <c>unsupported</c>.
/// See docs/driver-protocol.md.
/// </summary>
public static class DriverProtocol
{
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The capabilities a driver may announce; <c>list</c> and <c>run</c> are required.</summary>
    public static readonly ImmutableArray<string> Capabilities = ["list", "run", "graph", "parallel"];

    public static string Line(JsonObject message) => message.ToJsonString(Json);
}

/// <summary>
/// One test a driver lists: its id (unique within the tier, what <c>run</c> takes), a readable name, its source file, its
/// suite, and its group: the unit the driver's tool runs at no extra cost together (a .NET test class, a Go package), which
/// testwalk keeps in one batch. A test with no group is a unit of its own. <c>Repeats</c>: one run may report the id more
/// than once (a test built for two frameworks), so only the end of its run says that it passed.
/// <c>Inputs</c>: a digest of what the test's result depends on that testwalk cannot see (generated scenarios, a built driver);
/// <c>--resume</c> runs a proved test again when it differs. Without it the run's own inputs decide alone.
/// <c>Splits</c>: the group may be cut in two, its quick tests ahead of its slow ones, for one more start of the tool.
/// </summary>
public sealed record DriverTest(string Id, string? Name = null, string? File = null, string? Suite = null, string? Group = null, bool Repeats = false, string? Inputs = null, bool Splits = false)
{
    public string Display => Name ?? Id;
}

/// <summary>What became of one test in a driver's run.</summary>
public enum DriverOutcome { Pass, Fail, Skip }

/// <summary>
/// One test's result as the driver reports it the moment it is known: its outcome, its seconds, the
/// failure's message and output, and the argv that runs it alone (its reproduction), if the driver knows one.
/// <c>Final</c>: a failure that no later pass takes back, so no retry runs (a race: the order that shows it may not come again).
/// </summary>
public sealed record DriverEvent(string Test, DriverOutcome Outcome, double? Seconds, string? Message, string? Output,
    ImmutableArray<string> Repro, bool Final = false);

/// <summary>A driver's hello: its name and version and what it can do.</summary>
public sealed record DriverHello(string Driver, string Version, int Protocol, ImmutableArray<string> CapabilitiesList)
{
    public bool Can(string capability) => CapabilitiesList.Contains(capability);
}

/// <summary>The driver broke the protocol, faulted or answered <c>error</c>: never a verdict on the change.</summary>
public sealed class DriverFaultException(string message) : Exception(message);

/// <summary>Reads one reply line into its parts.</summary>
public static class DriverReplies
{
    public static JsonObject Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject ?? throw new DriverFaultException($"a reply that is not a JSON object: {Clip(line)}");
        }
        catch (JsonException e)
        {
            throw new DriverFaultException($"a reply that is not JSON ({e.Message}): {Clip(line)}");
        }
    }

    public static DriverEvent Event(JsonObject reply)
    {
        var test = reply["test"]?.GetValue<string>() ?? throw new DriverFaultException("an event with no test");
        var outcome = reply["outcome"]?.GetValue<string>() switch
        {
            "pass" => DriverOutcome.Pass,
            "fail" => DriverOutcome.Fail,
            "skip" => DriverOutcome.Skip,
            var other => throw new DriverFaultException($"event for {test}: outcome '{other}' is none of pass, fail, skip"),
        };
        ImmutableArray<string> repro = reply["repro"] is JsonArray argv ? [.. argv.Select(a => a!.GetValue<string>())] : [];
        return new DriverEvent(test, outcome, reply["seconds"]?.GetValue<double>(), reply["message"]?.GetValue<string>(),
            reply["output"]?.GetValue<string>(), repro, reply["final"]?.GetValue<bool>() ?? false);
    }

    public static ImmutableArray<DriverTest> Tests(JsonObject reply) =>
        reply["tests"] is JsonArray tests
            ? [.. tests.OfType<JsonObject>().Select(t => new DriverTest(
                t["id"]?.GetValue<string>() ?? throw new DriverFaultException("a listed test with no id"),
                t["name"]?.GetValue<string>(), t["file"]?.GetValue<string>(), t["suite"]?.GetValue<string>(), t["group"]?.GetValue<string>(),
                t["repeats"]?.GetValue<bool>() ?? false, t["inputs"]?.GetValue<string>(), t["splits"]?.GetValue<bool>() ?? false))]
            : throw new DriverFaultException("a list reply with no tests array");

    public static string Clip(string text) => text.Length <= 300 ? text : text[..300] + "…";
}
