using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Testwalk.Engine;

/// <summary>Keycloak answered an admin call with a status the runner did not expect, or did not answer it in time; the message names the call and the status, never a body that may hold a secret.</summary>
public sealed class KeycloakException(string message) : Exception(message);

/// <summary>
/// The admin REST API of this host's Keycloak, as the master realm's admin: a token by password
/// grant on <c>admin-cli</c>, then the realm calls. Every answer is judged by its status code.
/// <para>A token request is the dearest admin call (Keycloak hashes the admin password each time,
/// tens of milliseconds), so one token serves every call to the service in this process until
/// Keycloak refuses it (401, the master realm's tokens live a minute and a run's provisioning and
/// teardown may be minutes apart): then one new token is requested and the call made again. No
/// clock is read to guess the expiry; the refusal is the answer.</para>
/// <para>Each request has <paramref name="within"/> (<see cref="AnswerWithin"/>) to be answered; past it the call fails
/// with a <see cref="KeycloakException"/>. A cancellation the caller asked for stays a cancellation.</para>
/// </summary>
public sealed class KeycloakAdmin(HostService service, TimeSpan? within = null)
{
    /// <summary>How long Keycloak may take over one request. The dearest, a realm import, took at most 0.8 s alone and 2.1 s with three others beside it (Keycloak 26, 40 imports).</summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(15);

    private static readonly HttpClient Http = new();

    // The token each service and admin last got; replaced, never mutated, so a reader sees a whole one.
    private static readonly ConcurrentDictionary<(int Port, string User, string Password), string> Tokens = new();

    private (int, string, string) TokenKey => (service.Port, service.AdminUser, service.AdminPassword);

    public Uri Url { get; } = new($"http://{HostService.Host}:{service.Port}");

    /// <summary>The status of the master realm's admin token request: 200 when the admin credentials work.</summary>
    public async Task<HttpStatusCode> TokenStatusAsync(CancellationToken ct)
    {
        using var response = await RequestTokenAsync(ct);
        return response.StatusCode;
    }

    /// <summary>Imports <paramref name="realm"/> (a realm representation) as a new realm.</summary>
    public async Task CreateRealmAsync(JsonObject realm, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "admin/realms", () => new StringContent(realm.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        if (response.StatusCode != HttpStatusCode.Created)
            throw new KeycloakException($"importing realm {realm["realm"]} answered {(int)response.StatusCode} {response.ReasonPhrase}: {await ErrorOf(response, ct)}");
    }

    /// <summary>Deletes realm <paramref name="name"/>; a realm already gone is not an error.</summary>
    public async Task DeleteRealmAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"admin/realms/{Uri.EscapeDataString(name)}", null, ct);
        if (response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotFound))
            throw new KeycloakException($"deleting realm {name} answered {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    /// <summary>Whether realm <paramref name="name"/> exists.</summary>
    public async Task<bool> RealmExistsAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"admin/realms/{Uri.EscapeDataString(name)}", null, ct);
        return response.StatusCode switch
        {
            HttpStatusCode.OK => true,
            HttpStatusCode.NotFound => false,
            _ => throw new KeycloakException($"reading realm {name} answered {(int)response.StatusCode} {response.ReasonPhrase}"),
        };
    }

    /// <summary>The name of every realm on the service, <c>master</c> included.</summary>
    public async Task<IReadOnlyList<string>> RealmNamesAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "admin/realms?briefRepresentation=true", null, ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new KeycloakException($"listing the realms answered {(int)response.StatusCode} {response.ReasonPhrase}");
        var realms = await AnswerOf(response, ct) as JsonArray ?? throw new KeycloakException("listing the realms answered no list");
        return [.. realms.Select(r => (string)r!["realm"]!)];
    }

    /// <summary>Every user of realm <paramref name="name"/> by username, with their id (the subject of their tokens).</summary>
    public async Task<IReadOnlyDictionary<string, string>> UserSubjectsAsync(string name, CancellationToken ct)
    {
        var subjects = new Dictionary<string, string>(StringComparer.Ordinal);
        const int Page = 100;
        for (var first = 0; ; first += Page)
        {
            using var response = await SendAsync(HttpMethod.Get,
                $"admin/realms/{Uri.EscapeDataString(name)}/users?briefRepresentation=true&first={first}&max={Page}", null, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new KeycloakException($"listing the users of realm {name} answered {(int)response.StatusCode} {response.ReasonPhrase}");
            var users = await AnswerOf(response, ct) as JsonArray
                ?? throw new KeycloakException($"listing the users of realm {name} answered no list");
            foreach (var user in users)
                subjects[(string)user!["username"]!] = (string)user["id"]!;
            if (users.Count < Page) return subjects;
        }
    }

    private static async Task<JsonNode?> AnswerOf(HttpResponseMessage response, CancellationToken ct) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));

    /// <summary>
    /// Sends one admin call with the held token, or a new one when none is held; a 401 on a held
    /// token gets one new token and the call once more. <paramref name="content"/> makes the body
    /// afresh for each send, since a request is sent once.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken ct)
    {
        var held = Tokens.TryGetValue(TokenKey, out var token);
        if (!held) token = await NewTokenAsync(ct);
        var response = await SendWithAsync(token!, method, path, content, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !held) return response;
        response.Dispose();
        return await SendWithAsync(await NewTokenAsync(ct), method, path, content, ct);
    }

    private async Task<HttpResponseMessage> SendWithAsync(string token, HttpMethod method, string path, Func<HttpContent>? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(Url, path)) { Content = content?.Invoke() };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await AnswerAsync(request, ct);
    }

    private async Task<string> NewTokenAsync(CancellationToken ct)
    {
        using var response = await RequestTokenAsync(ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new KeycloakException($"the admin token request to {Url} answered {(int)response.StatusCode} {response.ReasonPhrase}; " +
                "the services file's admin password is not this Keycloak's");
        var token = (string)(await AnswerOf(response, ct))!["access_token"]!;
        Tokens[TokenKey] = token;
        return token;
    }

    private async Task<HttpResponseMessage> RequestTokenAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Url, "realms/master/protocol/openid-connect/token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = service.AdminUser,
                ["password"] = service.AdminPassword,
            }),
        };
        return await AnswerAsync(request, ct);
    }

    // The whole answer, its body included: what the callers read of it afterwards is in memory.
    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var limit = within ?? AnswerWithin;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limit);
        try
        {
            return await Http.SendAsync(request, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new KeycloakException($"{request.Method} {request.RequestUri} got no answer within {limit.TotalSeconds:0.#} s");
        }
    }

    // Keycloak's error body is a short JSON message ({"errorMessage": "..."}); it never echoes the representation sent.
    private static Task<string> ErrorOf(HttpResponseMessage response, CancellationToken ct) => response.Content.ReadAsStringAsync(ct);
}
