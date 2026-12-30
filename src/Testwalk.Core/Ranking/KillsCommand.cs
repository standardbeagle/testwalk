using System.Collections.Immutable;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Reports;

namespace Testwalk.Ranking;

/// <summary>
/// <c>testwalk kills &lt;folder&gt; [--json]</c>: which test catches which fault, read from the reports of runs that
/// were made already (<see cref="KillRuns"/>), and the tests ranked by it (<see cref="KillMatrix"/>). It runs nothing and
/// changes nothing.
/// </summary>
public static class KillsCommand
{
    public static async Task<int> RunAsync(IReadOnlyList<string> args, string workingDirectory, TextWriter stdout, TextWriter stderr)
    {
        var json = args.Contains("--json");
        string[] rest = [.. args.Where(a => a != "--json")];
        var folder = rest is [var named] && !named.StartsWith('-') ? Path.GetFullPath(named, workingDirectory) : null;
        if (folder is null || !Directory.Exists(folder))
        {
            await stderr.WriteLineAsync("testwalk: kills takes one folder, which holds a folder 'none' and one per fault, and --json");
            return CheckExitCodes.Usage;
        }
        KillRuns runs;
        try
        {
            runs = KillRuns.Read(folder);
        }
        catch (Exception e) when (e is CheckUnreadableException or IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"testwalk: {e.Message}");
            return CheckExitCodes.Unreadable;
        }
        var matrix = new KillMatrix(runs.Without, runs.With);
        var ranked = matrix.Rank();
        var heldOut = matrix.HeldOut();
        await stdout.WriteLineAsync(json ? Json(runs, matrix, ranked, heldOut) : Text(runs, matrix, ranked, heldOut));
        if (matrix.Faults.Length > 0 || runs.Traces.Values.Any(t => t.Judged > 0)) return CheckExitCodes.Pass;
        await stderr.WriteLineAsync("testwalk: nothing was judged: it takes a test that passes without a fault, and the reports of a run with one");
        return CheckExitCodes.Vacuous;
    }

    private static string Text(KillRuns runs, KillMatrix matrix, ImmutableArray<RankedTest> ranked, (int Held, ImmutableArray<string> Unsure, ImmutableArray<string> Lost) heldOut)
    {
        var o = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var caught = matrix.Faults.Count(f => matrix.KillersOf(f).Length > 0);
        var open = matrix.Faults.Count(f => matrix.KillersOf(f).Length == 0 && matrix.UnseenWith(f) > 0);
        o.WriteLine($"{matrix.Judged} tests pass without a fault, {ranked.Length - matrix.Judged} do not or did not run; {caught} of {matrix.Faults.Length} faults are caught by a test{(open > 0 ? $"; {open} may be, by tests their runs do not show" : "")}");
        foreach (var run in runs.With)
        {
            var traces = !runs.Traces.TryGetValue(run.Fault, out var said) ? "" : said.Judged == 0 ? "; its traces say nothing" : $"; by {said.By.Length} of {said.Judged} traces";
            o.WriteLine(matrix.WhyNotJudged(run.Fault) is { } why ? $"  {run.Fault}: not judged ({why}){traces}"
                : $"  {run.Fault}: caught by {matrix.KillersOf(run.Fault).Length} tests{(matrix.UnseenWith(run.Fault) is > 0 and var unseen ? $" ({unseen} not seen)" : "")}{traces}");
        }
        foreach (var group in ranked.GroupBy(r => r.Standing))
        {
            o.WriteLine();
            o.WriteLine($"{Says(group.Key)} ({group.Count()}):");
            foreach (var r in group)
            {
                var time = r.Seconds is { } s ? s.ToString("0.000", CultureInfo.InvariantCulture) + " s" : "no time";
                o.WriteLine($"  {time,10}  {r.Name}{(r.Why is { } why ? $"  ({why})" : r.Kills.Length > 0 ? $"  [{string.Join(", ", r.Added.Length > 0 ? r.Added : r.Kills)}]" : "")}");
            }
        }
        if (caught > 0)
        {
            o.WriteLine();
            o.WriteLine($"Ranked without one fault at a time, the tests that would be kept still catch {heldOut.Held} of {caught}" +
                $"{(heldOut.Unsure.Length > 0 ? $"; caught only by tests that are not judged: {string.Join(", ", heldOut.Unsure)}" : "")}{(heldOut.Lost.Length > 0 ? $"; lost: {string.Join(", ", heldOut.Lost)}" : "")}.");
        }
        o.Write("This speaks about these faults only. It is no reason by itself to delete a test.");
        return o.ToString();
    }

    private static string Says(Standing standing) => standing switch
    {
        Standing.Alone => "catch a fault no other test catches",
        Standing.Adds => "add faults to those above, most per second first",
        Standing.NotJudged => "not judged",
        Standing.Covered => "catch only faults the tests above catch",
        Standing.Nothing => "catch none of these faults",
        _ => throw new ArgumentOutOfRangeException(nameof(standing), standing, "not a standing"),
    };

    private static string Json(KillRuns runs, KillMatrix matrix, ImmutableArray<RankedTest> ranked, (int Held, ImmutableArray<string> Unsure, ImmutableArray<string> Lost) heldOut) => new JsonObject
    {
        ["schema"] = "testwalk.kills/1",
        ["judged"] = matrix.Judged,
        ["faults"] = new JsonArray([.. runs.With.Select(r => new JsonObject
        {
            ["name"] = r.Fault,
            ["notJudged"] = matrix.WhyNotJudged(r.Fault),
            ["tests"] = Names(matrix.WhyNotJudged(r.Fault) is null ? matrix.KillersOf(r.Fault) : []),
            ["notSeen"] = matrix.WhyNotJudged(r.Fault) is null ? matrix.UnseenWith(r.Fault) : matrix.Judged,
            ["traces"] = runs.Traces.GetValueOrDefault(r.Fault) is { Judged: > 0 } said ? Names(said.By) : null,
            ["tracesJudged"] = runs.Traces.GetValueOrDefault(r.Fault)?.Judged,
        })]),
        ["tests"] = new JsonArray([.. ranked.Select(r => new JsonObject
        {
            ["name"] = r.Name, ["standing"] = JsonNamingPolicy.CamelCase.ConvertName(r.Standing.ToString()), ["seconds"] = r.Seconds is { } s ? Math.Round(s, 4) : null,
            ["kills"] = Names(r.Kills), ["alone"] = Names(r.Alone), ["added"] = Names(r.Added), ["why"] = r.Why,
        })]),
        ["heldOut"] = new JsonObject { ["held"] = heldOut.Held, ["unsure"] = Names(heldOut.Unsure), ["lost"] = Names(heldOut.Lost) },
    }.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static JsonArray Names(IEnumerable<string> names) => new([.. names.Select(n => (JsonNode?)n)]);
}
