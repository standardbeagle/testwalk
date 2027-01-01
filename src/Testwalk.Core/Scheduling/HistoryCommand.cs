using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Reports;

namespace Testwalk.Scheduling;

/// <summary>
/// <c>testwalk history [--tier &lt;name&gt;] [--json]</c>: what testwalk remembers of this repository's tests, the
/// likeliest to fail first: each test's chance of failing, mean seconds, recent results and flake mark.
/// </summary>
public static class HistoryCommand
{
    public static async Task<int> RunAsync(IReadOnlyList<string> args, string repo, string home, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string? tier = null;
        var json = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--json") json = true;
            else if (args[i] == "--tier" && i + 1 < args.Count) tier = args[++i];
            else
            {
                await stderr.WriteLineAsync("testwalk: history takes --tier <name> and --json");
                return CheckExitCodes.Usage;
            }
        }
        var key = await ChangeContext.RepositoryKeyAsync(repo, ct);
        var path = TestHistory.FileFor(TestHistory.DirectoryUnder(home), key);
        var records = TestHistory.Load(path).Records
            .Where(r => tier is null || r.Tier == tier)
            .Select(r => (Record: r, Chance: Scheduler.FailChance(r.Recent)))
            .OrderByDescending(r => r.Chance).ThenBy(r => r.Record.Tier, StringComparer.Ordinal).ThenBy(r => r.Record.Id, StringComparer.Ordinal)
            .ToArray();
        if (json)
        {
            await stdout.WriteLineAsync(new JsonObject
            {
                ["schema"] = "testwalk.history/1",
                ["file"] = path,
                ["tests"] = new JsonArray([.. records.Select(r => new JsonObject
                {
                    ["tier"] = r.Record.Tier, ["id"] = r.Record.Id, ["file"] = r.Record.File, ["failChance"] = Math.Round(r.Chance, 3),
                    ["meanSeconds"] = Math.Round(r.Record.MeanSeconds, 3), ["cores"] = r.Record.Cores, ["memMb"] = r.Record.MemMb,
                    ["recent"] = r.Record.Recent, ["flaky"] = r.Record.IsFlake,
                    ["lastSeen"] = r.Record.LastSeen, ["lastFail"] = r.Record.LastFail,
                })]),
            }.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return CheckExitCodes.Pass;
        }
        await stdout.WriteLineAsync($"{records.Length} tests remembered ({path})");
        foreach (var (r, chance) in records)
            await stdout.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{chance,5:0.00}  {r.MeanSeconds,8:0.000} s  {r.Recent,-20}  {(r.IsFlake ? "flaky " : "")}{r.Tier}  {r.Id}"));
        return CheckExitCodes.Pass;
    }
}
