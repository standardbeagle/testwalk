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
/// One level's standing in a model that names its levels: how many of its scenarios were judged, why it is undriven, what it fails for
/// (null when it does not), and what was not checked there with the reason.
/// </summary>
public sealed record LevelVerdict(string Level, ModelStanding Standing, int Judged = 0, string? Why = null, string? Failure = null)
{
    public ImmutableArray<string> NotChecked { get; init; } = [];
}

/// <summary>
/// One model's standing in a tier or a run: why it is undriven, whether it is on the project's <c>known-undriven</c> list,
/// what it fails for (null when it does not), and the actions (<c>Order.archive</c>) its driver has no binding for.
/// </summary>
public sealed record ModelVerdict(string Model, ModelStanding Standing, string? Why = null, bool Known = false, string? Failure = null)
{
    public ImmutableSortedSet<string> Unbound { get; init; } = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);

    /// <summary>The standing at each level the model names, lowest first; empty for a model that names none.</summary>
    public ImmutableArray<LevelVerdict> Levels { get; init; } = [];

    /// <summary>The lowest level at which the product differs from the model; null when it differs at none.</summary>
    public string? FirstFailedLevel { get; init; }

    /// <summary>A model that names its levels is driven when each of them is, and fails for each that fails.</summary>
    public static ModelVerdict AtLevels(string model, ImmutableArray<LevelVerdict> levels)
    {
        static string? Join(IEnumerable<string?> reasons) => string.Join("; ", reasons.OfType<string>()) is { Length: > 0 } all ? all : null;
        var driven = levels.All(l => l.Standing == ModelStanding.Driven);
        return new(model, driven ? ModelStanding.Driven : ModelStanding.Undriven,
            Join(levels.Select(l => l.Why is null ? null : $"level {l.Level}: {l.Why}")), Failure: Join(levels.Select(l => l.Failure))) { Levels = levels };
    }

    /// <summary>The test a model's standing is reported as, which <c>--select</c> takes too.</summary>
    public string Id => IdOf(Model);

    public static string IdOf(string model) => $"driven {model}";

    /// <summary>
    /// One verdict per model over the run's tiers: driven when any tier drove it, and an action is unbound only when no
    /// tier that drove the model has a binding for it. Levels are merged one by one, so tiers that each drive one add up.
    /// </summary>
    public static ImmutableArray<ModelVerdict> Merge(IEnumerable<ModelVerdict> tiers) =>
    [
        .. tiers.GroupBy(v => v.Model, StringComparer.Ordinal).Select(g =>
        {
            if (g.Any(v => !v.Levels.IsEmpty)) return MergeLevels(g.Key, [.. g.Where(v => !v.Levels.IsEmpty)]);
            var best = g.OrderBy(v => v.Standing == ModelStanding.Driven ? 0 : 1).ThenBy(v => v.Failure is null ? 1 : 0).First();
            return best.Standing != ModelStanding.Driven ? best : best with
            {
                Unbound = g.Where(v => v.Standing == ModelStanding.Driven).Select(v => v.Unbound).Aggregate((a, b) => a.Intersect(b)),
            };
        }).OrderBy(v => v.Model, StringComparer.Ordinal),
    ];

    private static ModelVerdict MergeLevels(string model, ImmutableArray<ModelVerdict> tiers)
    {
        var merged = AtLevels(model, [.. tiers.SelectMany(v => v.Levels).GroupBy(l => l.Level, StringComparer.Ordinal)
            .OrderBy(l => LevelEvidence.Names.IndexOf(l.Key))
            .Select(l => l.OrderBy(v => v.Standing == ModelStanding.Driven ? 0 : 1).ThenBy(v => v.Failure is null ? 1 : 0).First())]);
        var marked = tiers.FirstOrDefault(v => v.Known) ?? tiers.FirstOrDefault(v => v.Standing == merged.Standing && v.Failure is not null);
        return merged with
        {
            Known = merged.Standing != ModelStanding.Driven && marked is { Known: true },
            Why = merged.Standing != ModelStanding.Driven && marked is { Known: true } ? marked.Why : merged.Why,
            Failure = marked is { Known: true } ? null : merged.Failure ?? marked?.Failure,
            FirstFailedLevel = tiers.Select(v => v.FirstFailedLevel).OfType<string>().OrderBy(l => LevelEvidence.Names.IndexOf(l)).FirstOrDefault(),
        };
    }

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
                if (v.FirstFailedLevel is { } first) model["firstFailedLevel"] = first;
                if (!v.Levels.IsEmpty) model["levels"] = new JsonArray([.. v.Levels.Select(l =>
                {
                    var level = new JsonObject { ["level"] = l.Level, ["standing"] = l.Standing.ToString().ToLowerInvariant(), ["judged"] = l.Judged };
                    if ((l.Failure ?? l.Why) is { } because) level["why"] = because;
                    if (!l.NotChecked.IsEmpty) level["notChecked"] = new JsonArray([.. l.NotChecked.Select(n => (JsonNode)n)]);
                    return (JsonNode)level;
                })]);
                return (JsonNode)model;
            })]),
        };
    }

    /// <summary>The three counts in words: <c>1 driven, 2 undriven, 1 concept</c>.</summary>
    public static string Counts(ImmutableArray<ModelVerdict> verdicts) =>
        string.Join(", ", Enum.GetValues<ModelStanding>().Select(s => $"{verdicts.Count(v => v.Standing == s)} {s.ToString().ToLowerInvariant()}"));
}

/// <summary>What a tier's run nodes showed of one level the model names (<c>levels "classes" "api" "ui"</c>).</summary>
public sealed class LevelEvidence(string name)
{
    /// <summary>statewalk's levels, lowest first.</summary>
    public static readonly ImmutableArray<string> Names = ["classes", "api", "ui"];

    public string Name => name;

    /// <summary>Whether a run node came to its end at this level.</summary>
    public bool Ran { get; private set; }

    public int Judged { get; set; }

    public bool Broken { get; set; }

    /// <summary>statewalk's reason when something that can be done at the level was not, or nothing was.</summary>
    public string? Incomplete { get; private set; }

    public string? FirstUnchecked { get; set; }

    /// <summary>What was not checked, one entry for each reason.</summary>
    public ImmutableArray<string> NotChecked { get; private set; } = [];

    public void Read(JsonElement report)
    {
        Ran = true;
        var outcome = ModelEvidence.Text(report, "outcome");
        if (outcome == "error") Broken = true;
        if (outcome == "incomplete") Incomplete = ModelEvidence.Text(report, "message") ?? "statewalk says it is incomplete";
        NotChecked = NotCheckedOf(report);
    }

    /// <summary>
    /// The rows of a level's or a page's report that were not checked, by reason:
    /// <c>Order.approve o1@Draft by customer (role) and 2 more: the page shows a customer no approve button</c>. What
    /// the product disagreed at is left out: its scenario failed and says more.
    /// </summary>
    public static ImmutableArray<string> NotCheckedOf(JsonElement report) =>
        report.ValueKind != JsonValueKind.Object || !report.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array ? [] :
        [
            .. rows.EnumerateArray().Where(r => ModelEvidence.Text(r, "status") != "checked")
                .Select(r => (What: ModelEvidence.Text(r, "obligation") ?? "?", Why: ModelEvidence.Text(r, "note") ?? "no reason given"))
                .Where(r => r.Why != "the product disagreed here")
                .GroupBy(r => r.Why, StringComparer.Ordinal)
                .Select(g => $"{g.First().What}{(g.Count() > 1 ? $" and {g.Count() - 1} more" : "")}: {g.Key}"),
        ];
}

/// <summary>What one model's nodes showed in a tier, read from statewalk's reports as each node ends.</summary>
public sealed class ModelEvidence
{
    /// <summary>The kind statewalk gave the model; null when no report gave one (a statewalk before 1.9.0, or no report).</summary>
    public string? Kind { get; private set; }

    /// <summary>The scenarios that came to a verdict, pass or fail: each performed its steps on what the driver drives.</summary>
    public int Judged { get; private set; }

    /// <summary>The <c>statewalk run</c> nodes that came to their end, by slot; a run of one page is none of them.</summary>
    public ImmutableHashSet<string> Ran { get; private set; } = [];

    /// <summary>The levels a report says the model names, lowest first.</summary>
    public IEnumerable<LevelEvidence> Levels => _levels.Values.OrderBy(l => LevelEvidence.Names.IndexOf(l.Name));

    /// <summary>The lowest level at which the product differed from the model.</summary>
    public string? FirstFailedLevel { get; private set; }

    private readonly Dictionary<string, LevelEvidence> _levels = new(StringComparer.Ordinal);

    /// <summary>Why the first scenario that was not checked was not.</summary>
    public string? FirstUnchecked { get; private set; }

    /// <summary>A node that was refused or did not run has said so itself; nothing more is known of the model.</summary>
    public bool Broken { get; set; }

    public ImmutableSortedSet<string> Unbound { get; private set; } = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);

    public void Read(ModelCheck check, JsonElement report)
    {
        if (Text(report, "kind") is { } kind) Kind = kind;
        // A page is part of a level, so walking it counts for none.
        if (check.Page is not null) return;
        LevelEvidence? only = null;
        if (report.TryGetProperty("levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
            foreach (var level in levels.EnumerateArray())
            {
                // check gives the names; run gives an object for each level it ran.
                var ran = level.ValueKind == JsonValueKind.Object;
                if ((ran ? Text(level, "level") : level.ValueKind == JsonValueKind.String ? level.GetString() : null) is not { } name) continue;
                var seen = At(name);
                if (!ran) continue;
                seen.Read(level);
                // With one binder statewalk runs one level, and its scenarios don't name it.
                only = levels.GetArrayLength() == 1 ? seen : null;
            }
        if (check.Command != "run") return;
        Ran = Ran.Add(check.Slot);
        if (Text(report, "firstFailedLevel") is { } failed && (FirstFailedLevel is null || LevelEvidence.Names.IndexOf(failed) < LevelEvidence.Names.IndexOf(FirstFailedLevel)))
            FirstFailedLevel = failed;
        if (!report.TryGetProperty("scenarios", out var scenarios) || scenarios.ValueKind != JsonValueKind.Array) return;
        foreach (var scenario in scenarios.EnumerateArray())
        {
            var level = Text(scenario, "level") is { } at ? At(at) : only;
            var failure = scenario.TryGetProperty("failure", out var f) && f.ValueKind == JsonValueKind.Object ? f : (JsonElement?)null;
            switch (Text(scenario, "outcome"))
            {
                case "error" when level is not null:
                    level.Broken = true;
                    break;
                case "error":
                    Broken = true;
                    break;
                case "not_checked" when level is not null:
                    // The level's own rows name what its driver has no binding for.
                    if (failure is { } reason) level.FirstUnchecked ??= Text(reason, "message");
                    break;
                case "not_checked":
                    if (failure is not { } why) break;
                    FirstUnchecked ??= Text(why, "message");
                    if (Text(why, "kind") == "unsupported" && why.TryGetProperty("action", out var step) && step.ValueKind == JsonValueKind.Object)
                        Unbound = Unbound.Add($"{Text(step, "machine")}.{Text(step, "action")}");
                    break;
                default:
                    Judged++;
                    if (level is not null) level.Judged++;
                    break;
            }
        }
    }

    private LevelEvidence At(string level) => _levels.TryGetValue(level, out var seen) ? seen : _levels[level] = new LevelEvidence(level);

    internal static string? Text(JsonElement of, string name) =>
        of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// The rule on what a model owes: an application model is driven against the application, or its tier fails, unless the
/// project's <c>known-undriven</c> list carries it from before; a concept model owes no driver. A model that names its levels
/// is driven at each of them. The test file's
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
        var atLevels = ModelVerdict.AtLevels(path, [.. seen.Levels.Select(l => JudgeLevel(l, seen, nodes))]) with { FirstFailedLevel = seen.FirstFailedLevel };
        if (!atLevels.Levels.IsEmpty)
        {
            if (atLevels.Standing == ModelStanding.Driven)
                return atLevels with { Failure = listed ? $"it is driven at every level now: take it off {KnownUndriven.Node}, so that it stays driven" : null };
            if (!listed) return atLevels;
            return known.Refused(path) is { } no
                ? atLevels with { Failure = $"no application code ran for this application model: {no}" }
                : atLevels with { Failure = null, Known = true, Why = $"on {KnownUndriven.Node}: it is not driven at {string.Join(", ", atLevels.Levels.Where(l => l.Standing != ModelStanding.Driven).Select(l => l.Level))}" };
        }
        if (seen.Judged > 0)
            return new(path, ModelStanding.Driven, Failure: listed ? $"it is driven now: take it off {KnownUndriven.Node}, so that it stays driven" : null) { Unbound = seen.Unbound };

        ModelVerdict Undriven(string? why = null, string? failure = null) =>
            new(path, ModelStanding.Undriven, why, listed && failure is null, failure is null ? null : $"no application code ran for this application model: {failure}") { Unbound = seen.Unbound };

        if (listed && known.Refused(path) is { } refused) return Undriven(failure: refused);
        if (listed) return Undriven($"on {KnownUndriven.Node}: no application code ran for it");
        if (seen.Broken) return Undriven("a check of it was refused or did not run");
        if (!seen.Ran.IsEmpty) return Undriven(failure: $"its driver judged none of its scenarios{(seen.FirstUnchecked is { } first ? $" ({first})" : "")}");
        if (nodes.FirstOrDefault(n => n.Check.Command == "run" && n.Check.Page is null) is { Tier: { } driving })
            return Undriven($"what drives it, in tier '{driving}', is not part of this run");
        if (nodes.Any(n => n.Check.Page is not null))
            return Undriven(failure: $"a run of one page counts for no level. Add a `statewalk \"run\"` node with \"--binders\" and no \"{ModelCheck.PageOption}\", which runs every level the model names");
        return Undriven(failure: "no `statewalk \"run\"` node drives it. Write its driver, or give its model node kind=\"concept\" when it is about a design"
            + (seen.Kind is null ? " (this statewalk does not say a model's kind, so every model counts as the application's; 1.9.0 does)" : ""));
    }

    private static LevelVerdict JudgeLevel(LevelEvidence level, ModelEvidence seen, (string Tier, ModelCheck Check)[] nodes)
    {
        if (level.Judged > 0 && level.Incomplete is null) return new(level.Name, ModelStanding.Driven, level.Judged) { NotChecked = level.NotChecked };

        LevelVerdict Undriven(string? why = null, string? failure = null) =>
            new(level.Name, ModelStanding.Undriven, level.Judged, why, failure) { NotChecked = level.NotChecked };
        LevelVerdict Unrun(string why) => Undriven(failure: $"no application code ran for this application model at level {level.Name}: {why}");

        if (level.Judged > 0) return Undriven(failure: $"level {level.Name} was not run through: {level.Incomplete}");
        if (level.Broken || seen.Broken) return Undriven("a check of it was refused or did not run");
        if (level.Ran) return Unrun($"its driver judged none of its scenarios{((level.FirstUnchecked ?? level.Incomplete) is { } first ? $" ({first})" : "")}");
        if (nodes.FirstOrDefault(n => n.Check.MayDrive(level.Name) && !seen.Ran.Contains(n.Check.Slot)) is { Tier: { } driving })
            return Undriven($"what drives it, in tier '{driving}', is not part of this run");
        return Unrun("no `statewalk \"run\"` node runs it there. A node with \"--binders\" and no \"--binder\" runs every level the model names");
    }
}
