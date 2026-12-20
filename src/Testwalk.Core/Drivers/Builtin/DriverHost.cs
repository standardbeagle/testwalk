using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Testwalk.Drivers.Builtin;

/// <summary>One built-in driver: what it lists, runs and relates. Each test's event goes to <c>emit</c> the moment it is known.</summary>
public interface IBuiltinDriver
{
    string Name { get; }

    bool HasGraph { get; }

    /// <summary>Takes the driver's arguments (the tier's <c>driver</c> node after its name) and the repository root.</summary>
    Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct);

    Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct);

    /// <summary>Runs <paramref name="ids"/>, in order as far as the tool allows; returns the tool's exit and a short note.</summary>
    Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct);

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
                            ["id"] = id, ["op"] = "hello", ["driver"] = driver.Name, ["version"] = Engine.TestAdapters.Version,
                            ["protocol"] = DriverProtocol.Version,
                            ["capabilities"] = new JsonArray(driver.HasGraph ? ["list", "run", "graph"] : ["list", "run"]),
                        });
                        break;
                    case "list":
                        var tests = await driver.ListAsync(ct);
                        await Send(new JsonObject
                        {
                            ["id"] = id, ["op"] = "list",
                            ["tests"] = new JsonArray([.. tests.Select(t => (JsonNode)new JsonObject
                            {
                                ["id"] = t.Id, ["name"] = t.Name, ["file"] = t.File, ["suite"] = t.Suite, ["group"] = t.Group,
                            })]),
                        });
                        break;
                    case "run":
                        ImmutableArray<string> ids = request["ids"] is JsonArray i ? [.. i.Select(x => x!.GetValue<string>())] : [];
                        var reports = request["reports"]?.GetValue<string>() ?? Path.GetTempPath();
                        var (exit, said) = await driver.RunAsync(ids, reports, e => Send(EventReply(id, e)), ct);
                        await Send(new JsonObject { ["id"] = id, ["op"] = "done", ["exitCode"] = exit, ["output"] = said });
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

    public static JsonObject EventReply(int id, DriverEvent e) => new()
    {
        ["id"] = id, ["op"] = "event", ["test"] = e.Test,
        ["outcome"] = e.Outcome.ToString().ToLowerInvariant(),
        ["seconds"] = e.Seconds, ["message"] = e.Message, ["output"] = e.Output,
        ["repro"] = e.Repro.IsDefaultOrEmpty ? null : new JsonArray([.. e.Repro.Select(r => (JsonNode)r)]),
    };
}
