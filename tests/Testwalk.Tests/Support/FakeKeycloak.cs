using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// The admin calls a run makes of a Keycloak, on a loopback port: what a real one cannot be asked for in a test, one that
/// stops answering while a run uses it. <see cref="Silent"/> takes each connection and never answers; disposed, it refuses them.
/// </summary>
public sealed class FakeKeycloak : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, JsonObject> _realms = new(StringComparer.Ordinal) { ["master"] = [] };

    public FakeKeycloak()
    {
        var port = Runs.LoopbackPort.Pick();
        Service = new HostService(HostServiceKind.Keycloak, "26", "testwalk-fake-kc26", port, "admin", "a-fake-admin-password");
        _listener.Prefixes.Add($"http://{HostService.Host}:{port}/");
        _listener.Start();
        _ = ServeAsync();
    }

    public HostService Service { get; }

    /// <summary>Set, every request from now on waits for an answer that never comes.</summary>
    public volatile bool Silent;

    private readonly TaskCompletionSource _leftWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once a request has come while it was <see cref="Silent"/>: its caller waits for the answer now.</summary>
    public Task LeftWaiting => _leftWaiting.Task;

    /// <summary>The realms it holds, <c>master</c> aside.</summary>
    public IEnumerable<string> Realms => _realms.Keys.Where(r => r != "master");

    public void AddRealm(string name) => _realms[name] = [];

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }
            if (Silent)
            {
                _leftWaiting.TrySetResult();
                continue;
            }
            var (status, body) = await AnswerAsync(context.Request);
            context.Response.StatusCode = (int)status;
            if (body is not null)
            {
                context.Response.ContentType = "application/json";
                await using var writer = new StreamWriter(context.Response.OutputStream);
                await writer.WriteAsync(body.ToJsonString());
            }
            context.Response.Close();
        }
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> AnswerAsync(HttpListenerRequest request)
    {
        var path = request.Url!.AbsolutePath.Trim('/').Split('/');
        if (path[^1] == "token") return (HttpStatusCode.OK, new JsonObject { ["access_token"] = "a-token" });
        switch (request.HttpMethod, path.Length)
        {
            case ("POST", 2):
                using (var reader = new StreamReader(request.InputStream))
                {
                    var realm = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
                    _realms[(string)realm["realm"]!] = realm;
                }
                return (HttpStatusCode.Created, null);
            case ("GET", 2):
                return (HttpStatusCode.OK, new JsonArray([.. _realms.Keys.Select(r => new JsonObject { ["realm"] = r })]));
            case ("DELETE", 3):
                return (_realms.TryRemove(path[2], out _) ? HttpStatusCode.NoContent : HttpStatusCode.NotFound, null);
            case ("GET", 3):
                return _realms.ContainsKey(path[2]) ? (HttpStatusCode.OK, new JsonObject { ["realm"] = path[2] }) : (HttpStatusCode.NotFound, null);
            case ("GET", 4) when path[3] == "users":
                var users = (_realms[path[2]]["users"] as JsonArray ?? []).Select((user, i) => new JsonObject
                {
                    ["username"] = ((string)user!["username"]!).ToLowerInvariant(),
                    ["id"] = $"user-{i}",
                });
                return (HttpStatusCode.OK, new JsonArray([.. users]));
            default:
                return (HttpStatusCode.NotImplemented, null);
        }
    }

    public void Dispose() => _listener.Close();
}
