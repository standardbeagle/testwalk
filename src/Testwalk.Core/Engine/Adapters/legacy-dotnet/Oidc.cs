// Worktrack.Testing {{worktrack-version}} sha256:{{content-sha256}}: written by `worktrack test init dotnet`; refresh it with init, never edit it.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Worktrack.Testing;

/// <summary>Access tokens for the run's realm users, from the run's confidential client.</summary>
public static class Oidc
{
    private sealed record Token(string AccessToken, long RefreshAt);

    private static readonly HttpClient Http = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<Token>>> Tokens = new(StringComparer.Ordinal);

    /// <summary>
    /// An access token for <paramref name="user"/> (a key of <c>WORKTRACK_TEST_OIDC_USERS</c>), by a
    /// direct grant at the issuer's token endpoint. One request per user serves every test until
    /// half its lifetime is gone; then the next caller fetches a new one. A failed request is not
    /// cached: it throws to its callers and the next call asks again.
    /// </summary>
    public static async Task<string> TokenAsync(string user)
    {
        var slot = Tokens.GetOrAdd(user, NewSlot);
        var token = await Settle(user, slot);
        if (Stopwatch.GetTimestamp() < token.RefreshAt) return token.AccessToken;

        // One renewal takes the slot; a caller that lost the race awaits the winner's.
        var renewal = NewSlot(user);
        if (!Tokens.TryUpdate(user, renewal, slot)) renewal = Tokens.GetOrAdd(user, NewSlot);
        return (await Settle(user, renewal)).AccessToken;
    }

    private static Lazy<Task<Token>> NewSlot(string user) => new(() => FetchAsync(user));

    private static async Task<Token> Settle(string user, Lazy<Task<Token>> slot)
    {
        try
        {
            return await slot.Value;
        }
        catch
        {
            Tokens.TryRemove(new KeyValuePair<string, Lazy<Task<Token>>>(user, slot));
            throw;
        }
    }

    // Keycloak is the runner's only OIDC service, so its token endpoint is a fixed path under the
    // issuer; a discovery read would add a request to every process for the same answer.
    private static async Task<Token> FetchAsync(string user)
    {
        var users = TestServices.OidcUsers;
        if (!users.TryGetValue(user, out var account))
            throw new InvalidOperationException(
                $"no user '{user}' in WORKTRACK_TEST_OIDC_USERS; it names {string.Join(", ", users.Keys)}");
        var endpoint = new Uri(TestServices.OidcIssuer.TrimEnd('/') + "/protocol/openid-connect/token");
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = TestServices.OidcClientId,
            ["client_secret"] = TestServices.OidcClientSecret,
            ["username"] = account.Username,
            ["password"] = account.Password,
        });

        var asked = Stopwatch.GetTimestamp();
        using var response = await Http.PostAsync(endpoint, form);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"token request for '{user}' at {endpoint} answered {(int)response.StatusCode}: {body}");

        using var json = JsonDocument.Parse(body);
        var accessToken = json.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException($"token response for '{user}' at {endpoint} has a null access_token");
        var lifetimeSeconds = json.RootElement.GetProperty("expires_in").GetDouble();
        return new Token(accessToken, asked + (long)(lifetimeSeconds / 2 * Stopwatch.Frequency));
    }
}
