using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Testwalk.Engine;
using Xunit.Abstractions;

namespace Testwalk.Tests;

/// <summary>
/// One run of the realm export, holding its tier on the host's shared Keycloak, so the class's
/// facts are read off one realm: importing a realm is about a second of Keycloak's own work, the
/// whole of a run's setup, and the facts beside it are a token request each. The run is released,
/// and its exit judged, when the class ends.
/// </summary>
public sealed class HeldRealmRun : IAsyncLifetime
{
    public const string Plan = "keycloak \"26\" {\n  realm \"tests/realm.json\"\n}\n";

    public static string PlanWithTier => Plan + RunnerGround.Tier("auth", "  needs \"keycloak\"\n");

    public RunnerGround Ground { get; } = RunnerGround.Create(PlanWithTier);

    public HostService Keycloak { get; private set; } = null!;

    public HeldTier Held { get; private set; } = null!;

    public Dictionary<string, string> Env => Held.Env;

    public string Realm => $"wtt-{Env["TESTWALK_TEST_RUN"]}";

    public async Task InitializeAsync()
    {
        Keycloak = await SharedTestServices.Keycloak();
        await SharedTestServices.Serve(Ground);
        Ground.Write("tests/realm.json", RealmExports.App().ToJsonString());
        Ground.Cases("auth", "a passed 0.01");
        Ground.HoldTier("auth");
        var running = HostServicesFixture.Run(Ground);
        Held = await Ground.UntilHeld("auth", running);
    }

    public async Task DisposeAsync()
    {
        try
        {
            var run = await Held.Release();
            if (run.Exit != 0) throw new InvalidOperationException($"the held realm run failed once released:\n{run}");
        }
        finally
        {
            Ground.Dispose();
        }
    }
}

/// <summary>
/// A run's own realm, end to end on the host's shared Keycloak: the env contract names it, only
/// the generated credentials log in, and a second run of the same export gets a realm of its own
/// and drops it at its end. Every credential is judged by Keycloak's status code alone. These tests
/// carry <c>Service=keycloak</c>: each holds a realm import or a password grant, Keycloak's own work.
/// </summary>
[Trait("Tier", "Integration")]
[Trait("Service", "keycloak")]
public sealed class RunRealmTests(HeldRealmRun held, ITestOutputHelper output) : IClassFixture<HeldRealmRun>
{
    private static readonly HttpClient Http = new();

    private Dictionary<string, string> Env => held.Env;

    private JsonObject Users => JsonNode.Parse(Env["TESTWALK_TEST_OIDC_USERS"])!.AsObject();

    [Fact]
    public void The_env_contract_names_the_run_s_realm_its_client_a_generated_secret_and_the_export_s_users()
    {
        Assert.Equal($"http://127.0.0.1:{held.Keycloak.Port}/realms/{held.Realm}", Env["TESTWALK_TEST_OIDC_ISSUER"]);
        Assert.Equal($"https://{KeycloakTls.Host}/realms/{held.Realm}", Env["TESTWALK_TEST_OIDC_HTTPS_ISSUER"]);
        Assert.Equal("app", Env["TESTWALK_TEST_OIDC_CLIENT_ID"]);
        Assert.NotEqual(RealmExports.ExportedSecret, Env["TESTWALK_TEST_OIDC_CLIENT_SECRET"]);
        Assert.Equal(["Bob", "alice"], Users.Select(u => u.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Each_user_logs_in_with_its_generated_password_as_the_subject_the_env_names()
    {
        foreach (var (_, user) in Users)
        {
            var (status, subject) = await Token(Env["TESTWALK_TEST_OIDC_CLIENT_SECRET"], (string)user!["username"]!, (string)user["password"]!);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal((string)user["subject"]!, subject);
        }
    }

    [Fact]
    public async Task The_export_s_password_and_secret_log_no_one_in()
    {
        var secret = Env["TESTWALK_TEST_OIDC_CLIENT_SECRET"];
        foreach (var (name, _) in Users)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Token(secret, name, RealmExports.ExportedPassword)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Token(RealmExports.ExportedSecret, "alice", (string)Users["alice"]!["password"]!)).Status);
    }

    // One project's runs import one export again and again: ids from the export would collide.
    [Fact]
    public async Task A_second_run_of_the_export_gets_a_realm_of_its_own_and_drops_it_at_its_end()
    {
        using var other = RunnerGround.Create(HeldRealmRun.PlanWithTier);
        await SharedTestServices.Serve(other);
        other.Write("tests/realm.json", RealmExports.App().ToJsonString());
        other.Cases("auth", "a passed 0.01");

        var second = await HostServicesFixture.Run(other);

        Assert.True(second.Exit == 0, second.ToString());
        var realm = $"wtt-{other.EnvContract("auth")["TESTWALK_TEST_RUN"]}";
        Assert.NotEqual(held.Realm, realm);
        Assert.False(await new KeycloakAdmin(held.Keycloak).RealmExistsAsync(realm, CancellationToken.None), $"realm {realm} outlived its run");
        Assert.True(await new KeycloakAdmin(held.Keycloak).RealmExistsAsync(held.Realm, CancellationToken.None), "the second run's teardown took the held run's realm");
        output.WriteLine($"setup: {second.Stderr.Split('\n').Single(l => l.StartsWith("services", StringComparison.Ordinal))}");
    }

    private async Task<(HttpStatusCode Status, string? Subject)> Token(string secret, string username, string password)
    {
        using var response = await Http.PostAsync($"{Env["TESTWALK_TEST_OIDC_ISSUER"]}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = Env["TESTWALK_TEST_OIDC_CLIENT_ID"],
                ["client_secret"] = secret,
                ["username"] = username,
                ["password"] = password,
                ["scope"] = "openid",
            }));
        if (response.StatusCode != HttpStatusCode.OK) return (response.StatusCode, null);
        var token = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var payload = ((string)token["id_token"]!).Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        var claims = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))).RootElement;
        return (response.StatusCode, claims.GetProperty("sub").GetString());
    }
}
