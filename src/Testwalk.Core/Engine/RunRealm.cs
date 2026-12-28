using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>A user of the run's realm as the env contract names it: its username, the password generated for it, and its subject.</summary>
public sealed record RealmUser(string Username, string Password, string Subject);

/// <summary>
/// The run's own Keycloak realm, <c>wtt-&lt;run&gt;</c>, imported from the project's realm export
/// (DESIGN "Host test services"). The export is the project's, but no secret in it works: every
/// confidential client gets a generated secret and every user a generated password, and the ids
/// the export carries are dropped, since Keycloak's ids are unique across realms and a second
/// import of one export would collide with the first.
/// <para>The client the env contract names is the export's one confidential client that is not
/// Keycloak's own (<c>account</c>, <c>admin-cli</c>, ...) and not bearer-only: a test gets a token
/// for a user from it by the direct grant. An export with none or several such is refused rather
/// than guessed between. Its users are named in <c>TESTWALK_TEST_OIDC_USERS</c> by username,
/// service-account users aside (they have no password; their client's secret is theirs).</para>
/// </summary>
public sealed class RunRealm(HostService service, KeycloakPlan plan, string run, string repo, RunLedger ledger)
{
    /// <summary>The clients every Keycloak realm has, which an export carries and no test logs in through.</summary>
    public static readonly ImmutableHashSet<string> BuiltInClients =
        ["account", "account-console", "admin-cli", "broker", "realm-management", "security-admin-console"];

    public string Realm => $"wtt-{run}";

    public string Issuer => $"http://{HostService.Host}:{service.Port}/realms/{Realm}";

    /// <summary>
    /// The same realm as Keycloak itself reaches it over https, by a certificate it trusts (<see cref="KeycloakTls"/>): what a test gives
    /// Keycloak as the issuer of a sign-in provider. The name leads nowhere outside Keycloak's container.
    /// </summary>
    public string HttpsIssuer => $"https://{KeycloakTls.Host}/realms/{Realm}";

    /// <summary>Imports the realm and reads its users' subjects back; <paramref name="hold"/> learns every secret before Keycloak does.</summary>
    public async Task<(string ClientId, string ClientSecret, ImmutableDictionary<string, RealmUser> Users)> ProvisionAsync(
        Action<string, string> hold, CancellationToken ct)
    {
        var path = Path.Combine(repo, plan.Realm);
        JsonObject realm;
        try
        {
            realm = JsonNode.Parse(await File.ReadAllTextAsync(path, ct)) as JsonObject
                ?? throw new CheckUnreadableException($"{plan.Realm} (line {plan.Line}) is not a realm export: it is not a JSON object");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            throw new CheckUnreadableException($"keycloak realm {plan.Realm} (line {plan.Line}) cannot be read: {e.Message}");
        }

        var exportedId = (realm["id"] as JsonValue)?.GetValue<string>();
        StripIds(realm, exportedId);
        realm["realm"] = Realm;
        realm["enabled"] = true;

        string? clientId = null;
        string? clientSecret = null;
        foreach (var client in (realm["clients"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Flag(client, "publicClient") || Flag(client, "bearerOnly")) continue;
            var id = (string?)client["clientId"] ?? throw new CheckUnreadableException($"{plan.Realm}: a client has no clientId");
            var secret = PostgresAdmin.NewPassword();
            hold($"oidc client {id} secret", secret);
            client["secret"] = secret;
            if (BuiltInClients.Contains(id)) continue;
            if (clientId is not null)
                throw new CheckUnreadableException(
                    $"{plan.Realm} has two confidential clients, {clientId} and {id}; the env contract names one (TESTWALK_TEST_OIDC_CLIENT_ID), so make the other public or bearer-only");
            if (!Flag(client, "directAccessGrantsEnabled"))
                throw new CheckUnreadableException(
                    $"{plan.Realm}: client {id} does not enable direct access grants; a test gets a user's token from it by the direct grant, so set \"directAccessGrantsEnabled\": true");
            (clientId, clientSecret) = (id, secret);
        }
        if (clientId is null || clientSecret is null)
            throw new CheckUnreadableException(
                $"{plan.Realm} has no confidential client of its own (not public, not bearer-only, not one of Keycloak's {string.Join(", ", BuiltInClients.Order())}); the tests get tokens through one");

        var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var user in (realm["users"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (user["serviceAccountClientId"] is not null) continue;
            var username = (string?)user["username"] ?? throw new CheckUnreadableException($"{plan.Realm}: a user has no username");
            var password = PostgresAdmin.NewPassword();
            hold($"oidc user {username} password", password);
            passwords[username] = password;
            user["credentials"] = new JsonArray(new JsonObject { ["type"] = "password", ["value"] = password, ["temporary"] = false });
        }

        var admin = new KeycloakAdmin(service);
        ledger.Add(new LedgerRealm(Realm, service.Port));
        await admin.CreateRealmAsync(realm, ct);
        var subjects = await admin.UserSubjectsAsync(Realm, ct);
        var users = ImmutableDictionary.CreateBuilder<string, RealmUser>(StringComparer.Ordinal);
        foreach (var (username, password) in passwords)
        {
            // Keycloak keeps usernames lower case; the export's spelling is the name a test asks for.
            var subject = subjects.TryGetValue(username.ToLowerInvariant(), out var s) ? s
                : throw new KeycloakException($"realm {Realm} has no user {username} after its import");
            users[username] = new RealmUser(username, password, subject);
        }
        return (clientId, clientSecret, users.ToImmutable());
    }

    /// <summary>The placeholders and the env contract variables the tiers get for the run's realm.</summary>
    public (Dictionary<string, string> Placeholders, Dictionary<string, string> Variables) Values(
        string clientId, string clientSecret, ImmutableDictionary<string, RealmUser> users)
    {
        var usersJson = new JsonObject();
        foreach (var (name, user) in users.OrderBy(u => u.Key, StringComparer.Ordinal))
            usersJson[name] = new JsonObject { ["username"] = user.Username, ["password"] = user.Password, ["subject"] = user.Subject };
        return (
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["oidc.issuer"] = Issuer,
                ["oidc.https_issuer"] = HttpsIssuer,
                ["oidc.client_id"] = clientId,
                ["oidc.client_secret"] = clientSecret,
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["TESTWALK_TEST_OIDC_ISSUER"] = Issuer,
                ["TESTWALK_TEST_OIDC_HTTPS_ISSUER"] = HttpsIssuer,
                ["TESTWALK_TEST_OIDC_CLIENT_ID"] = clientId,
                ["TESTWALK_TEST_OIDC_CLIENT_SECRET"] = clientSecret,
                ["TESTWALK_TEST_OIDC_USERS"] = usersJson.ToJsonString(),
            });
    }

    /// <summary>
    /// Drops every <c>id</c> and <c>containerId</c>, and each <c>parentId</c> naming the exported
    /// realm (Keycloak sets it to the new realm). A <c>parentId</c> naming anything else links two
    /// components by an id that is gone, so it is refused.
    /// </summary>
    private void StripIds(JsonNode? node, string? exportedId)
    {
        switch (node)
        {
            case JsonObject o:
                o.Remove("id");
                o.Remove("containerId");
                if (o["parentId"] is JsonValue parent)
                {
                    if ((string?)parent != exportedId)
                        throw new CheckUnreadableException(
                            $"{plan.Realm} links a component to its parent by id ({(string?)parent}); the runner drops the export's ids, so it cannot import that link");
                    o.Remove("parentId");
                }
                foreach (var (_, child) in o.ToArray()) StripIds(child, exportedId);
                break;
            case JsonArray a:
                foreach (var child in a) StripIds(child, exportedId);
                break;
        }
    }

    private static bool Flag(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
