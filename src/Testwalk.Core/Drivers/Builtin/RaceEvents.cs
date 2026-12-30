using System.Collections.Immutable;
using Testwalk.Reports;

namespace Testwalk.Drivers.Builtin;

/// <summary>How the built-in drivers tell the races of one run of their tool, once it has ended.</summary>
internal static class RaceEvents
{
    /// <summary>
    /// Tells each race that no failed test has told: as the failure of the test it belongs to, when <paramref name="testOf"/>
    /// names one that has not failed (it may have passed: a detector lets the test go on), else as a failed result of its
    /// own, under <paramref name="group"/>. No retry takes one back: run alone, a test has nothing to race with. Those it fails are added to <paramref name="failed"/>.
    /// </summary>
    /// <param name="repro">The command that runs a test again, or, for null, all that ran here.</param>
    public static async Task TellAsync(IEnumerable<RaceReport> untold, Func<RaceReport, string?> testOf, HashSet<string> failed, string group,
        Func<string?, ImmutableArray<string>> repro, Func<DriverEvent, Task> emit)
    {
        var races = untold.Select(r => (Race: r, Test: testOf(r) is { } t && !failed.Contains(t) ? t : null)).ToArray();
        foreach (var of in races.Where(r => r.Test is not null).GroupBy(r => r.Test!, r => r.Race, StringComparer.Ordinal))
        {
            failed.Add(of.Key);
            await emit(new DriverEvent(of.Key, DriverOutcome.Fail, 0, Message(of), string.Join('\n', of.Select(r => r.Report)), repro(of.Key), Final: true));
        }
        foreach (var (race, _) in races.Where(r => r.Test is null).DistinctBy(r => r.Race.Name))
            await emit(new DriverEvent($"{group}: {race.Name}", DriverOutcome.Fail, 0, race.Message, race.Report, repro(null), Final: true));
    }

    public static string Message(IEnumerable<RaceReport> races) => string.Join("; ", races.Select(r => r.Message).Distinct(StringComparer.Ordinal));
}
