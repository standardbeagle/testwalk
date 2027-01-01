using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Testwalk.Engine;
using Testwalk.Runs;

namespace Testwalk.Drivers.Builtin;

/// <summary>One built-in driver: what it lists, runs and relates. Each test's event goes to <c>emit</c> the moment it is known.</summary>
public interface IBuiltinDriver
{
    string Name { get; }

    bool HasGraph { get; }

    /// <summary>
    /// Whether a fresh driver may be sent <c>run</c> after <c>hello</c> alone (no <c>list</c>), several of them at once in
    /// one tree: testwalk then runs each batch in its own driver process, in parallel slots.
    /// </summary>
    bool Parallel => false;

    /// <summary>Takes the driver's arguments (the tier's <c>driver</c> node after its name) and the repository root.</summary>
    Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct);

    Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="ids"/>, in order as far as the tool allows; returns the tool's exit, a short note, and, when
    /// the tool was killed from outside (SIGKILL: the OOM killer, a memory limit), why: the tests it did not report then
    /// never ran, and testwalk runs them again rather than failing them.
    /// </summary>
    Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct);

    /// <summary>
    /// A run request's tests as this driver's tool runs them: a tool process for each part, one after the other. Each is run, and what
    /// it took is measured, by itself.
    /// </summary>
    IEnumerable<ImmutableArray<string>> Parts(ImmutableArray<string> ids) => [ids];

    /// <summary>Set by <see cref="RunAsync"/> when its tool was killed from outside; read once after it returns, then cleared.</summary>
    string? TakeVoid() => null;

    Task<ImmutableArray<string>> GraphAsync(ImmutableArray<string> changed, CancellationToken ct);
}

/// <summary>
/// Serves the driver protocol (<see cref="DriverProtocol"/>) on stdin and stdout for a built-in driver:
/// <c>testwalk driver &lt;name&gt;</c>. A request that throws is answered <c>error</c>; the driver goes on.
/// </summary>
public static class DriverHost
{
    public static IBuiltinDriver? Find(string name) => name switch
    {
        "dotnet" => new DotnetDriver(),
        "go" => new GoDriver(),
        "gtest" => new GtestDriver(),
        "ctest" => new CtestDriver(),
        "vitest" => new VitestDriver(),
        "playwright" => new PlaywrightDriver(),
        "cargo" => new CargoDriver(),
        _ => null,
    };

    public static async Task<int> ServeAsync(IBuiltinDriver driver, TextReader input, TextWriter output, TextWriter log, CancellationToken ct)
    {
        var write = new SemaphoreSlim(1, 1);
        async Task Send(JsonObject reply)
        {
            await write.WaitAsync(ct);
            try
            {
                await output.WriteLineAsync(reply.ToJsonString(DriverProtocol.Json));
                await output.FlushAsync(ct);
            }
            finally
            {
                write.Release();
            }
        }

        while (await input.ReadLineAsync(ct) is { } line)
        {
            if (line.Trim().Length == 0) continue;
            JsonObject request;
            try
            {
                request = DriverReplies.Parse(line);
            }
            catch (DriverFaultException e)
            {
                await log.WriteLineAsync($"testwalk driver {driver.Name}: {e.Message}");
                return 2;
            }
            var id = request["id"]?.GetValue<int>() ?? 0;
            var op = request["op"]?.GetValue<string>();
            try
            {
                switch (op)
                {
                    case "hello":
                        ImmutableArray<string> args = request["args"] is JsonArray a ? [.. a.Select(x => x!.GetValue<string>())] : [];
                        await driver.StartAsync(request["root"]?.GetValue<string>() ?? Environment.CurrentDirectory, args, ct);
                        await Send(new JsonObject
                        {
                            ["id"] = id, ["op"] = "hello", ["driver"] = driver.Name, ["version"] = TestAdapters.Version,
                            ["protocol"] = DriverProtocol.Version,
                            ["capabilities"] = new JsonArray([.. Capabilities(driver).Select(c => (JsonNode)c)]),
                        });
                        break;
                    case "list":
                        var tests = await driver.ListAsync(ct);
                        await Send(new JsonObject
                        {
                            ["id"] = id, ["op"] = "list",
                            ["tests"] = new JsonArray([.. tests.Select(t => (JsonNode)new JsonObject
                            {
                                ["id"] = t.Id, ["name"] = t.Name, ["file"] = t.File, ["suite"] = t.Suite, ["group"] = t.Group, ["splits"] = t.Splits ? true : null, ["repeats"] = t.Repeats ? true : null, ["inputs"] = t.Inputs,
                            })]),
                        });
                        break;
                    case "run":
                        ImmutableArray<string> ids = request["ids"] is JsonArray i ? [.. i.Select(x => x!.GetValue<string>())] : [];
                        var reports = request["reports"]?.GetValue<string>() ?? Path.GetTempPath();
                        var exit = 0;
                        string? said = null, killed = null;
                        foreach (var part in driver.Parts(ids))
                        {
                            var (ended, note, cost) = await MeasuredAsync(part, () => driver.RunAsync(part, reports, e => Send(EventReply(id, e)), ct));
                            exit = Math.Max(exit, ended);
                            if (note is not null) said = said is null ? note : $"{said}\n{note}";
                            killed = driver.TakeVoid();
                            if (killed is not null) break;
                            if (cost is not null) await Send(CostReply(id, cost));
                        }
                        await Send(new JsonObject { ["id"] = id, ["op"] = "done", ["exitCode"] = exit, ["output"] = said, ["void"] = killed });
                        break;
                    case "graph":
                        ImmutableArray<string> changed = request["changed"] is JsonArray c ? [.. c.Select(x => x!.GetValue<string>())] : [];
                        var related = await driver.GraphAsync(changed, ct);
                        await Send(new JsonObject { ["id"] = id, ["op"] = "graph", ["related"] = new JsonArray([.. related.Select(r => (JsonNode)r)]) });
                        break;
                    case "bye":
                        return 0;
                    default:
                        await Send(new JsonObject { ["id"] = id, ["op"] = "unsupported", ["message"] = $"no op '{op}'" });
                        break;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await Send(new JsonObject { ["id"] = id, ["op"] = "error", ["message"] = e.Message });
            }
        }
        return 0;
    }

    // What the tool's whole tree took, its build with it: this process starts nothing else meanwhile. No cost where the system measures none.
    private static async Task<(int Exit, string? Note, ToolCost? Cost)> MeasuredAsync(ImmutableArray<string> tests, Func<Task<(int, string?)>> run)
    {
        var (host, clock) = (RunProcesses.Host, System.Diagnostics.Stopwatch.StartNew());
        var (before, stalled) = (host.EndedProcessorTime(), host.CpuPressure.SomeTotal());
        await using var memory = new PeakMemory();
        var (exit, note) = await run();
        var seconds = clock.Elapsed;
        if (before is not { } from || host.EndedProcessorTime() is not { } to) return (exit, note, null);
        return (exit, note, new ToolCost(tests, Math.Round(seconds.TotalSeconds, 3), Math.Round((to - from).TotalSeconds, 3),
            memory.Bytes is { } bytes ? (int)Math.Ceiling(bytes / (1024.0 * 1024)) : null,
            Math.Round(HostLoad.Over(stalled, host.CpuPressure.SomeTotal(), seconds)?.Stall ?? 0, 3)));
    }

    public static JsonObject CostReply(int id, ToolCost cost) => new()
    {
        ["id"] = id, ["op"] = "cost", ["tests"] = new JsonArray([.. cost.Tests.Select(t => (JsonNode)t)]),
        ["seconds"] = cost.Seconds, ["processorSeconds"] = cost.ProcessorSeconds, ["memMb"] = cost.MemMb, ["stall"] = cost.Stall,
    };

    /// <summary>What a built-in driver announces: list and run, graph when it has one, parallel when a fresh driver may run a batch alone.</summary>
    public static IEnumerable<string> Capabilities(IBuiltinDriver driver)
    {
        yield return "list";
        yield return "run";
        if (driver.HasGraph) yield return "graph";
        if (driver.Parallel) yield return "parallel";
    }

    public static JsonObject EventReply(int id, DriverEvent e) => new()
    {
        ["id"] = id, ["op"] = "event", ["test"] = e.Test,
        ["outcome"] = e.Outcome.ToString().ToLowerInvariant(),
        ["seconds"] = e.Seconds, ["message"] = e.Message, ["output"] = e.Output,
        ["repro"] = e.Repro.IsDefaultOrEmpty ? null : new JsonArray([.. e.Repro.Select(r => (JsonNode)r)]),
        ["final"] = e.Final ? true : null,
    };
}
