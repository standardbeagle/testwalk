using System.Text.Json.Nodes;

namespace Testwalk.Tests;

/// <summary>Realm exports as a project tracks them: ids, a secret and passwords included, none of which a run may keep.</summary>
public static class RealmExports
{
    public const string ExportedSecret = "the-exported-client-secret";
    public const string ExportedPassword = "the-exported-password";

    /// <summary>A realm with one confidential client of its own (<c>app</c>), a public one, Keycloak's own, two users and a service account.</summary>
    public static JsonObject App() => new()
    {
        ["id"] = "4b1f0c8e-exported-realm-id",
        ["realm"] = "app",
        ["enabled"] = true,
        ["clients"] = new JsonArray(
            Client("app", confidential: true, directGrant: true),
            Client("web", confidential: false, directGrant: true),
            Client("worker", confidential: false, directGrant: false, bearerOnly: true),
            Client("admin-cli", confidential: false, directGrant: true),
            Client("broker", confidential: true, directGrant: false)),
        ["users"] = new JsonArray(User("alice"), User("Bob"), new JsonObject
        {
            ["id"] = "svc-id",
            ["username"] = "service-account-app",
            ["enabled"] = true,
            ["serviceAccountClientId"] = "app",
        }),
        ["components"] = new JsonObject
        {
            ["org.keycloak.keys.KeyProvider"] = new JsonArray(new JsonObject
            {
                ["id"] = "key-id",
                ["name"] = "rsa-generated",
                ["providerId"] = "rsa-generated",
                ["parentId"] = "4b1f0c8e-exported-realm-id",
                ["config"] = new JsonObject { ["priority"] = new JsonArray("100") },
            }),
        },
    };

    public static JsonObject Client(string id, bool confidential, bool directGrant, bool bearerOnly = false) => new()
    {
        ["id"] = $"{id}-exported-id",
        ["clientId"] = id,
        ["enabled"] = true,
        ["publicClient"] = !confidential && !bearerOnly,
        ["bearerOnly"] = bearerOnly,
        ["directAccessGrantsEnabled"] = directGrant,
        ["standardFlowEnabled"] = false,
        ["secret"] = confidential ? ExportedSecret : null,
        ["protocol"] = "openid-connect",
    };

    private static JsonObject User(string name) => new()
    {
        ["id"] = $"{name}-exported-id",
        ["username"] = name,
        ["enabled"] = true,
        ["email"] = $"{name.ToLowerInvariant()}@example.test",
        ["emailVerified"] = true,
        ["firstName"] = name,
        ["lastName"] = "Test",
        ["credentials"] = new JsonArray(new JsonObject { ["type"] = "password", ["value"] = ExportedPassword, ["temporary"] = false }),
    };
}
