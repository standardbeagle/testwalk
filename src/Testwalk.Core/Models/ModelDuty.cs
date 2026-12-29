using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Engine;

namespace Testwalk.Models;

/// <summary>
/// What a run says about the application by way of one model. <see cref="Driven"/>: a driver performed the model's
/// scenarios on the application, and at least one was judged. <see cref="Undriven"/>: an application model no scenario of
/// which was judged in this run, so nothing about the application is known from it. <see cref="Concept"/>: a model of a
/// design, which never says anything about the application.
/// </summary>
public enum ModelStanding { Driven, Undriven, Concept }

/// <summary>
/// One model's standing in a tier or a run: why it is undriven, whether it is on the project's <c>known-undriven</c> list,
/// what it fails for (null when it does not), and the actions (<c>Order.archive</c>) its driver has no binding for.
/// </summary>
public sealed record ModelVerdict(string Model, ModelStanding Standing, string? Why = null, bool Known = false, string? Failure = null)
{
    public ImmutableSortedSet<string> Unbound { get; init; } = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);

    /// <summary>The test a model's standing is reported as, which <c>--select</c> takes too.</summary>
    public string Id => IdOf(Model);

    public static string IdOf(string model) => $"driven {model}";

    /// <summary>
    /// One verdict per model over the run's tiers: driven when any tier drove it, and an action is unbound only when no
    /// tier that drove the model has a binding for it.
    /// </summary>
    public static ImmutableArray<ModelVerdict> Merge(IEnumerable<ModelVerdict> tiers) =>
    [
        .. tiers.GroupBy(v => v.Model, StringComparer.Ordinal).Select(g =>
        {
            var best = g.OrderBy(v => v.Standing == ModelStanding.Driven ? 0 : 1).ThenBy(v => v.Failure is null ? 1 : 0).First();
            return best.Standing != ModelStanding.Driven ? best : best with
            {
                Unbound = g.Where(v => v.Standing == ModelStanding.Driven).Select(v => v.Unbound).Aggregate((a, b) => a.Intersect(b)),
            };
        }).OrderBy(v => v.Model, StringComparer.Ordinal),
    ];

    /// <summary>The result line's <c>models</c>: the three counts, apart, and each model with its standing.</summary>
    public static JsonObject? Json(ImmutableArray<ModelVerdict> verdicts)
    {
        if (verdicts.IsEmpty) return null;
        int Count(ModelStanding standing) => verdicts.Count(v => v.Standing == standing);
        return new JsonObject
        {
            ["driven"] = Count(ModelStanding.Driven),
            ["undriven"] = Count(ModelStanding.Undriven),
            ["concept"] = Count(ModelStanding.Concept),
            ["list"] = new JsonArray([.. verdicts.Select(v =>
            {
                var model = new JsonObject { ["model"] = v.Model, ["standing"] = v.Standing.ToString().ToLowerInvariant() };
                if (v.Known) model["known"] = true;
                if ((v.Failure ?? v.Why) is { } why) model["why"] = why;
                if (!v.Unbound.IsEmpty) model["unbound"] = new JsonArray([.. v.Unbound.Select(a => (JsonNode)a)]);
                return (JsonNode)model;
            })]),
        };
    }

    /// <summary>The three counts in words: <c>1 driven, 2 undriven, 1 concept</c>.</summary>
    public static string Counts(ImmutableArray<ModelVerdict> verdicts) =>
        string.Join(", ", Enum.GetValues<ModelStanding>().Select(s => $"{verdicts.Count(v => v.Standing == s)} {s.ToString().ToLowerInvariant()}"));
}

/// <summary>What one model's nodes showed in a tier, read from statewalk's reports as each node ends.</summary>
public sealed class ModelEvidence
{
    /// <summary>The kind statewalk gave the model; null when no report gave one (a statewalk before 1.9.0, or no report).</summary>
    public string? Kind { get; private set; }

    /// <summary>The scenarios that came to a verdict, pass or fail: each performed its steps on what the driver drives.</summary>
    public int Judged { get; private set; }

    /// <summary>Whether a <c>statewalk run</c> node came to its end.</summary>
    public bool Ran { get; private set; }

    /// <summary>Why the first scenario that was not checked was not.</summary>
    public string? FirstUnchecked { get; private set; }

    /// <summary>A node that was refused or did not run has said so itself; nothing more is known of the model.</summary>
    public bool Broken { get; set; }

    public ImmutableSortedSet<string> Unbound { get; private set; } = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);

    public void Read(string command, JsonElement report)
    {
        if (Text(report, "kind") is { } kind) Kind = kind;
        if (command != "run") return;
        Ran = true;
        if (!report.TryGetProperty("scenarios", out var scenarios) || scenarios.ValueKind != JsonValueKind.Array) return;
        foreach (var scenario in scenarios.EnumerateArray())
        {
            var failure = scenario.TryGetProperty("failure", out var f) && f.ValueKind == JsonValueKind.Object ? f : (JsonElement?)null;
            switch (Text(scenario, "outcome"))
            {
                case "error":
                    Broken = true;
                    break;
                case "not_checked":
                    if (failure is not { } why) break;
                    FirstUnchecked ??= Text(why, "message");
                    if (Text(why, "kind") == "unsupported" && why.TryGetProperty("action", out var step) && step.ValueKind == JsonValueKind.Object)
                        Unbound = Unbound.Add($"{Text(step, "machine")}.{Text(step, "action")}");
                    break;
                default:
                    Judged++;
                    break;
            }
        }
    }

    private static string? Text(JsonElement of, string name) =>
        of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// The rule on what a model owes: an application model is driven against the application, or its tier fails, unless the
/// project's <c>known-undriven</c> list carries it from before; a concept model owes no driver. The test file's
/// <paramref name="tiers"/> are all of them, the ones this run leaves out too: a model whose driver runs in another tier has one.
/// <para>A concept model is one whose <c>model</c> node says <c>kind="concept"</c>, a hand-written TLA+ module (nothing
/// drives one), or one every node of the file expects to break (<c>--expect-violation</c>): a copy kept broken is about the
/// defect. A kw app's source is the application's own, so no model of it.</para>
/// </summary>
public sealed class ModelDuty(ImmutableArray<TestTier> tiers, KnownUndriven known, string repo)
{
    public ModelVerdict? Judge(string model, string tool, ModelEvidence seen)
    {
        if (tool == ModelCheck.Kw) return null;
        var path = KnownUndriven.Key(model, repo);
        if (tool == ModelCheck.Tlc) return new(path, ModelStanding.Concept);
        var nodes = tiers.SelectMany(t => t.Models.Select(m => (Tier: t.Name, Check: m)))
            .Where(n => n.Check.Tool == ModelCheck.Statewalk && KnownUndriven.Key(n.Check.Model, repo) == path).ToArray();
        var listed = known.Holds(path);

        if (seen.Kind == "concept" || nodes.Length > 0 && nodes.All(n => n.Check.ExpectsViolation))
            return new(path, ModelStanding.Concept, Failure: listed ? $"it is a concept model, which needs no driver: take it off {KnownUndriven.Node}" : null);
        if (seen.Judged > 0)
            return new(path, ModelStanding.Driven, Failure: listed ? $"it is driven now: take it off {KnownUndriven.Node}, so that it stays driven" : null) { Unbound = seen.Unbound };

        ModelVerdict Undriven(string? why = null, string? failure = null) =>
            new(path, ModelStanding.Undriven, why, listed && failure is null, failure is null ? null : $"no application code ran for this application model: {failure}") { Unbound = seen.Unbound };

        if (listed && known.Refused(path) is { } refused) return Undriven(failure: refused);
        if (listed) return Undriven($"on {KnownUndriven.Node}: no application code ran for it");
        if (seen.Broken) return Undriven("a check of it was refused or did not run");
        if (seen.Ran) return Undriven(failure: $"its driver judged none of its scenarios{(seen.FirstUnchecked is { } first ? $" ({first})" : "")}");
        if (nodes.FirstOrDefault(n => n.Check.Command == "run") is { Tier: { } driving })
            return Undriven($"what drives it, in tier '{driving}', is not part of this run");
        return Undriven(failure: "no `statewalk \"run\"` node drives it. Write its driver, or give its model node kind=\"concept\" when it is about a design"
            + (seen.Kind is null ? " (this statewalk does not say a model's kind, so every model counts as the application's; 1.9.0 does)" : ""));
    }
}
