using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Testwalk.Engine;

/// <summary>Keycloak answered an admin call with a status the runner did not expect; the message names the call and the status, never a body that may hold a secret.</summary>
public sealed class KeycloakException(string message) : Exception(message);

/// <summary>
/// The admin REST API of this host's Keycloak, as the master realm's admin: a token by password
/// grant on <c>admin-cli</c>, then the realm calls. Every answer is judged by its status code.
/// <para>A token request is the dearest admin call (Keycloak hashes the admin password each time,
/// tens of milliseconds), so one token serves every call to the service in this process until
/// Keycloak refuses it (401, the master realm's tokens live a minute and a run's provisioning and
/// teardown may be minutes apart): then one new token is requested and the call made again. No
/// clock is read to guess the expiry; the refusal is the answer.</para>
/// </summary>
public sealed class KeycloakAdmin(HostService service)
{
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
        using var response = await SendAsync(HttpMethod.Post, "admin/realms", () => JsonContent.Create(realm), ct);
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
        var realms = await response.Content.ReadFromJsonAsync<JsonArray>(ct) ?? throw new KeycloakException("listing the realms answered null");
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
            var users = await response.Content.ReadFromJsonAsync<JsonArray>(ct)
                ?? throw new KeycloakException($"listing the users of realm {name} answered null");
            foreach (var user in users)
                subjects[(string)user!["username"]!] = (string)user["id"]!;
            if (users.Count < Page) return subjects;
        }
    }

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
        return await Http.SendAsync(request, ct);
    }

    private async Task<string> NewTokenAsync(CancellationToken ct)
    {
        using var response = await RequestTokenAsync(ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new KeycloakException($"the admin token request to {Url} answered {(int)response.StatusCode} {response.ReasonPhrase}; " +
                "the services file's admin password is not this Keycloak's");
        var token = (string)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))!["access_token"]!;
        Tokens[TokenKey] = token;
        return token;
    }

    private Task<HttpResponseMessage> RequestTokenAsync(CancellationToken ct) =>
        Http.PostAsync(new Uri(Url, "realms/master/protocol/openid-connect/token"), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "admin-cli",
            ["username"] = service.AdminUser,
            ["password"] = service.AdminPassword,
        }), ct);

    // Keycloak's error body is a short JSON message ({"errorMessage": "..."}); it never echoes the representation sent.
    private static Task<string> ErrorOf(HttpResponseMessage response, CancellationToken ct) => response.Content.ReadAsStringAsync(ct);
}
