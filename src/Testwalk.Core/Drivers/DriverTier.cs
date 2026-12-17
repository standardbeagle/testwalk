using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Testwalk.Engine;
using Testwalk.Git;
using Testwalk.Notify;
using Testwalk.Reports;
using Testwalk.Scheduling;

namespace Testwalk.Drivers;

/// <summary>A tier's driver as the file declares it: a built-in (<c>driver "go" ...</c>) or any program (<c>driver-command ...</c>).</summary>
public sealed record TierDriver(string? Builtin, ImmutableArray<string> Args, int Line)
{
    /// <summary>The built-in drivers testwalk ships, each run as <c>testwalk driver &lt;name&gt;</c>.</summary>
    public static readonly ImmutableArray<string> Builtins = ["dotnet", "go", "gtest", "ctest", "vitest", "playwright", "cargo"];

    public string Name => Builtin ?? Path.GetFileName(Args[0]);
}

/// <summary>What a driver tier's run produced: the output a judge reads, and the flakes it labelled.</summary>
public sealed record DriverTierRun(ProcessOutput Output, ImmutableArray<string> Flakes, ImmutableArray<TestObservation> Seen, int NotRun);

/// <summary>
/// Runs one tier through its driver, failure-first: lists its tests, asks the driver's graph (and the module
/// map) what the change reaches, orders them (<see cref="Scheduler"/>), and runs them bucket by bucket, so the
/// likely failures run, and are reported (<see cref="Notifier"/>), first. A test that fails is run once more
/// alone (the tier's <c>flake-retries</c>, 1 unless it says otherwise): one that passes then is a flake,
/// labelled and remembered, and does not fail the tier. With fail-fast, the first failure that is not a flake
/// ends the tier after its batch. Every result is written as one JUnit file in the tier's reports directory,
/// named by test id, so the tier is judged, counted and handed to the caller as any JUnit tier is.
/// </summary>
public sealed class DriverTier(TestTier tier, TierDriver driver, RunOptions options, Notifier notifier, TextWriter lines, string run)
{
    public const string ReportFile = "testwalk-driver.xml";

    public async Task<DriverTierRun> RunAsync(LedgeredProcesses processes, ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables,
        string repo, string reports, ImmutableArray<string> selection, TestHistory history, CancellationToken ct)
    {
        var results = new Dictionary<string, Result>(StringComparer.Ordinal);
        var flakes = new List<string>();
        var seen = new List<TestObservation>();
        var log = new StringBuilder();
        await using var client = new DriverClient(processes.StartDriver($"tier '{tier.Name}' driver", argv, variables), driver.Name);
        var notRun = 0;
        int exit;
        try
        {
            var hello = await client.HelloAsync(repo, driver.Builtin is null ? [] : driver.Args, ct);
            if (!hello.Can("list") || !hello.Can("run"))
                throw new DriverFaultException($"driver {hello.Driver} does not announce list and run");
            var listed = await client.ListAsync(ct);
            // The protocol's ids are unique in a tier: results, history and selection are keyed by them.
            if (listed.GroupBy(t => t.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new CheckUnreadableException($"tier '{tier.Name}': driver {driver.Name} listed the test id '{twice.Key}' {twice.Count()} times; an id must be unique in its tier");
            var chosen = Select(listed, selection);
            var related = new HashSet<string>(await client.GraphAsync(options.ChangedFiles, ct), StringComparer.Ordinal);
            foreach (var id in ModuleRelated(chosen, options)) related.Add(id);
            var order = options.Schedule
                ? Scheduler.Order(tier.Name, chosen, history, new ScheduleContext(options.ChangedFiles.ToHashSet(StringComparer.Ordinal), related))
                : [.. chosen.Select(t => new ScheduledTest(t, Bucket.Rest, 0, 0))];
            await lines.WriteLineAsync($"{tier.Name}  driver {hello.Driver} {hello.Version}: {listed.Length} tests listed, {order.Length} to run"
                + (options.Schedule ? "  " + string.Join(", ", order.GroupBy(o => o.Bucket).Select(g => $"{g.Key.ToString().ToLowerInvariant()} {g.Count()}")) : ""));
            var byId = order.ToDictionary(o => o.Test.Id, o => o.Test, StringComparer.Ordinal);
            var stop = false;
            foreach (var batch in Batches(order))
            {
                if (stop)
                {
                    notRun += batch.Count;
                    continue;
                }
                var failed = new List<string>();
                var (_, said) = await client.RunAsync([.. batch.Select(b => b.Test.Id)], reports, async e =>
                {
                    var test = byId.GetValueOrDefault(e.Test) ?? new DriverTest(e.Test);
                    results[e.Test] = new Result(test, e);
                    if (e.Outcome == DriverOutcome.Fail)
                    {
                        failed.Add(e.Test);
                        // A failure that a retry may yet label a flake is told now: the point is to know at once.
                        await notifier.PublishAsync(Event("fail", test, e), ct);
                    }
                }, ct);
                if (said is { Length: > 0 }) log.AppendLine(said.TrimEnd());
                // A test asked for and never reported did not pass: the protocol has the driver report it failed.
                foreach (var missing in batch.Where(b => !results.ContainsKey(b.Test.Id)).Select(b => b.Test).ToArray())
                {
                    var e = new DriverEvent(missing.Id, DriverOutcome.Fail, null, $"driver {client.Hello?.Driver ?? driver.Name} never reported this test", null, []);
                    results[missing.Id] = new Result(missing, e);
                    await notifier.PublishAsync(Event("fail", missing, e), ct);
                }
                foreach (var id in failed)
                {
                    if (!await RetryAsync(client, byId[id], reports, results, ct)) continue;
                    flakes.Add(id);
                    var retried = results[id];
                    await notifier.PublishAsync(Event("flake", retried.Test, retried.Event), ct);
                }
                if (options.FailFast && results.Values.Any(r => r.Event.Outcome == DriverOutcome.Fail && !flakes.Contains(r.Event.Test))) stop = true;
            }
            await client.ByeAsync(ct);
        }
        catch (DriverFaultException e)
        {
            throw new CheckUnreadableException($"its driver faulted: {e.Message}; its stderr ends: {DriverReplies.Clip(client.Stderr().Trim())}");
        }
        exit = 0;
        foreach (var r in results.Values)
        {
            var outcome = flakes.Contains(r.Event.Test) ? 'K' : r.Event.Outcome switch { DriverOutcome.Pass => 'P', DriverOutcome.Fail => 'F', _ => 'S' };
            seen.Add(new TestObservation(tier.Name, r.Event.Test, r.Test.File, outcome, r.Event.Seconds));
            if (outcome == 'F') exit = 1;
        }
        WriteJunit(Path.Combine(reports, ReportFile), tier.Name, results.Values, flakes);
        var stderr = client.Stderr();
        var stdout = log.ToString();
        if (notRun > 0)
        {
            stdout += $"{notRun} tests not run after the first failure (fail-fast)\n";
            await lines.WriteLineAsync($"{tier.Name}  fail-fast: {notRun} tests not run after the first failure");
        }
        return new DriverTierRun(new ProcessOutput(exit, stdout, stderr), [.. flakes], [.. seen], notRun);
    }

    // Runs a failed test alone, up to the tier's retries; true when it passed, its passing result kept.
    private async Task<bool> RetryAsync(DriverClient client, DriverTest test, string reports, Dictionary<string, Result> results, CancellationToken ct)
    {
        for (var attempt = 0; attempt < tier.FlakeRetries; attempt++)
        {
            DriverEvent? again = null;
            await client.RunAsync([test.Id], reports, e =>
            {
                if (e.Test == test.Id) again = e;
                return Task.CompletedTask;
            }, ct);
            if (again?.Outcome == DriverOutcome.Pass)
            {
                results[test.Id] = new Result(test, again with { Message = results[test.Id].Event.Message });
                return true;
            }
        }
        return false;
    }

    /// <summary>The listed tests a selection names: each item matches a test whose id or name equals it or whose id contains it.</summary>
    public static ImmutableArray<DriverTest> Select(ImmutableArray<DriverTest> listed, ImmutableArray<string> selection) =>
        selection.IsDefaultOrEmpty
            ? listed
            : [.. listed.Where(t => selection.Any(s => t.Id == s || t.Name == s || t.Id.Contains(s, StringComparison.Ordinal)))];

    // The tests whose file a module owns that a changed file's module reaches (its own, or one using it).
    private static IEnumerable<string> ModuleRelated(ImmutableArray<DriverTest> tests, RunOptions options)
    {
        if (options.Modules.IsEmpty || options.ChangedFiles.IsDefaultOrEmpty) yield break;
        var owners = options.ChangedFiles.Select(options.Modules.Owner).OfType<Module>().Select(m => m.Name).Distinct();
        var reached = options.Modules.Reaching(owners);
        foreach (var test in tests)
        {
            if (test.File is { } file && reached.Any(m => m.Tests.Any(g => g.Matches(file)) || m.Owns(file))) yield return test.Id;
        }
    }

    /// <summary>The order cut where its bucket changes: one run request each, so the driver keeps the buckets' order.</summary>
    public static IEnumerable<List<ScheduledTest>> Batches(ImmutableArray<ScheduledTest> order)
    {
        var batch = new List<ScheduledTest>();
        foreach (var test in order)
        {
            if (batch.Count > 0 && batch[^1].Bucket != test.Bucket)
            {
                yield return batch;
                batch = [];
            }
            batch.Add(test);
        }
        if (batch.Count > 0) yield return batch;
    }

    private TestEvent Event(string kind, DriverTest test, DriverEvent e)
    {
        var repro = !e.Repro.IsDefaultOrEmpty ? e.Repro : options.ReproFor(tier.Name, test.Id);
        return new TestEvent(kind, run, tier.Name, test.Id, test.Name, test.File, e.Seconds, e.Message ?? e.Output, Shell.Join(repro), repro)
        {
            Output = TestEvent.Clip(e.Output),
        };
    }

    // The results as JUnit, a testcase per test named by its id; a flake passes, its first failure kept in its output.
    private static void WriteJunit(string path, string tier, IEnumerable<Result> results, List<string> flakes)
    {
        static string X(string? text) => Builtin.ToolProcess.Plain(text ?? "");
        var cases = results.OrderBy(r => r.Event.Test, StringComparer.Ordinal).Select(r =>
        {
            var element = new XElement("testcase", new XAttribute("name", X(r.Event.Test)));
            if (r.Test.File is { } file) element.Add(new XAttribute("file", file));
            if (r.Event.Seconds is { } s) element.Add(new XAttribute("time", s.ToString("0.###", CultureInfo.InvariantCulture)));
            if (r.Event.Outcome == DriverOutcome.Fail)
                element.Add(new XElement("failure", new XAttribute("message", X(r.Event.Message ?? "failed")), X(r.Event.Output ?? r.Event.Message)));
            else if (r.Event.Outcome == DriverOutcome.Skip)
                element.Add(new XElement("skipped"));
            if (flakes.Contains(r.Event.Test)) element.Add(new XElement("system-out", X($"flaky: failed, then passed alone ({r.Event.Message})")));
            return element;
        }).ToArray();
        new XDocument(new XElement("testsuites", new XElement("testsuite", new XAttribute("name", tier), new XAttribute("tests", cases.Length), cases)))
            .Save(path);
    }

    private sealed record Result(DriverTest Test, DriverEvent Event);
}

/// <summary>Quoting an argv as a POSIX shell reads it back.</summary>
public static class Shell
{
    public static string Join(IEnumerable<string> argv) => string.Join(' ', argv.Select(Quote));

    public static string Quote(string arg) =>
        arg.Length > 0 && arg.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:,+@%".Contains(c)) ? arg : "'" + arg.Replace("'", "'\\''") + "'";
}
