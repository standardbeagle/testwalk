using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Testwalk.Engine;

namespace Testwalk.Drivers;

/// <summary>
/// testwalk's side of the driver protocol (<see cref="DriverProtocol"/>): one request at a time, each
/// answered by lines carrying its id. A reply that is not JSON, names another id, or arrives after the
/// driver closed its stdout is a <see cref="DriverFaultException"/>, never a verdict on the change.
/// </summary>
/// <summary>A run request's end: the tool's exit, the driver's note, and its <c>void</c> when its tool was killed from outside.</summary>
public sealed record DriverDone(int ExitCode, string? Output, string? Void = null);

public sealed class DriverClient(DriverProcess process, string name) : IAsyncDisposable
{
    private int _next;

    public string Name { get; } = name;

    public DriverHello? Hello { get; private set; }

    public async Task<DriverHello> HelloAsync(string root, ImmutableArray<string> args, CancellationToken ct)
    {
        var reply = await AskAsync(new JsonObject
        {
            ["op"] = "hello", ["protocol"] = DriverProtocol.Version, ["root"] = root,
            ["args"] = new JsonArray([.. args.Select(a => JsonValue.Create(a))]),
        }, "hello", ct);
        var protocol = reply["protocol"]?.GetValue<int>() ?? DriverProtocol.Version;
        if (protocol != DriverProtocol.Version)
            throw new DriverFaultException($"driver {Name} speaks protocol {protocol}; testwalk speaks {DriverProtocol.Version}");
        ImmutableArray<string> capabilities = reply["capabilities"] is JsonArray caps ? [.. caps.Select(c => c!.GetValue<string>())] : ["list", "run"];
        Hello = new DriverHello(reply["driver"]?.GetValue<string>() ?? Name, reply["version"]?.GetValue<string>() ?? "?", protocol, capabilities);
        return Hello;
    }

    public async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct) =>
        DriverReplies.Tests(await AskAsync(new JsonObject { ["op"] = "list" }, "list", ct));

    /// <summary>The tests the driver says <paramref name="changed"/> reach; empty when it has no graph.</summary>
    public async Task<ImmutableArray<string>> GraphAsync(IReadOnlyCollection<string> changed, CancellationToken ct)
    {
        if (Hello?.Can("graph") != true || changed.Count == 0) return [];
        var reply = await AskAsync(new JsonObject { ["op"] = "graph", ["changed"] = new JsonArray([.. changed.Select(c => JsonValue.Create(c))]) },
            "graph", ct);
        return reply["related"] is JsonArray related ? [.. related.Select(r => r!.GetValue<string>())] : [];
    }

    /// <summary>
    /// Runs <paramref name="ids"/> in that order as far as the driver can, calling <paramref name="onEvent"/>
    /// for each test the moment its event arrives and <paramref name="onCost"/> for what each tool process took; returns the driver's exit for the batch, the output it gave, and
    /// its <c>void</c>: why the tests it did not report never ran (its tool was killed from outside), if it says so.
    /// </summary>
    public async Task<DriverDone> RunAsync(IReadOnlyList<string> ids, string reports, Func<DriverEvent, Task> onEvent,
        CancellationToken ct, Action<ToolCost>? onCost = null)
    {
        var id = ++_next;
        await process.SendAsync(DriverProtocol.Line(new JsonObject
        {
            ["id"] = id, ["op"] = "run", ["ids"] = new JsonArray([.. ids.Select(i => JsonValue.Create(i))]), ["reports"] = reports,
        }), ct);
        while (true)
        {
            var reply = await NextAsync(id, "run", ct);
            switch (reply["op"]?.GetValue<string>())
            {
                case "event":
                    await onEvent(DriverReplies.Event(reply));
                    break;
                case "cost":
                    onCost?.Invoke(DriverReplies.Cost(reply));
                    break;
                case "done":
                    return new DriverDone(reply["exitCode"]?.GetValue<int>() ?? 0, reply["output"]?.GetValue<string>(), reply["void"]?.GetValue<string>());
                default:
                    throw new DriverFaultException($"driver {Name} answered run with '{reply["op"]}', not event, cost or done");
            }
        }
    }

    public async Task ByeAsync(CancellationToken ct)
    {
        try
        {
            await process.SendAsync(DriverProtocol.Line(new JsonObject { ["id"] = ++_next, ["op"] = "bye" }), ct);
        }
        catch (IOException)
        {
            // It already exited; its exit says how.
        }
    }

    public string Stderr() => process.Stderr();

    /// <summary>Closes the driver's stdin and waits for it to exit, killing its group past <paramref name="grace"/>.</summary>
    public async Task CloseAsync(TimeSpan grace, CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(grace);
        await process.CloseAsync(bounded.Token);
    }

    public ValueTask DisposeAsync() => process.DisposeAsync();

    private async Task<JsonObject> AskAsync(JsonObject request, string op, CancellationToken ct)
    {
        var id = ++_next;
        request["id"] = id;
        await process.SendAsync(DriverProtocol.Line(request), ct);
        var reply = await NextAsync(id, op, ct);
        if (reply["op"]?.GetValue<string>() != op)
            throw new DriverFaultException($"driver {Name} answered {op} with '{reply["op"]}'");
        return reply;
    }

    private async Task<JsonObject> NextAsync(int id, string op, CancellationToken ct)
    {
        while (true)
        {
            var line = await process.ReadLineAsync(ct)
                ?? throw new DriverFaultException($"driver {Name} closed its output before it answered {op}; its stderr: {DriverReplies.Clip(process.Stderr().Trim())}");
            if (line.Trim().Length == 0) continue;
            var reply = DriverReplies.Parse(line);
            if (reply["id"]?.GetValue<int>() != id)
                throw new DriverFaultException($"driver {Name} answered request {reply["id"]} while {op} ({id}) was asked");
            switch (reply["op"]?.GetValue<string>())
            {
                case "error":
                    throw new DriverFaultException($"driver {Name} could not {op}: {reply["message"]}");
                case "unsupported":
                    throw new DriverFaultException($"driver {Name} does not support {op}");
                default:
                    return reply;
            }
        }
    }
}
