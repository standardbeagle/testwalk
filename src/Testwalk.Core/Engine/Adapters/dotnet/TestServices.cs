// Testwalk.Testing {{testwalk-version}} sha256:{{content-sha256}}: written by `testwalk init dotnet`; refresh it with init, never edit it.
using System.Data.Common;
using System.Text.Json;

namespace Testwalk.Testing;

/// <summary>One user of the run's realm, as <c>TESTWALK_TEST_OIDC_USERS</c> names it.</summary>
public sealed record OidcUser(string Username, string Password, string Subject);

/// <summary>
/// The env contract <c>testwalk</c> hands every tier, typed. Each member reads its variables
/// when it is read, so a tier without a service still reads the rest; a variable that is missing or
/// empty throws naming it. Nothing here has a default: the runner provisions, the tests read.
/// </summary>
public static class TestServices
{
    public static string Run => Required("TESTWALK_TEST_RUN");

    public static string Tier => Required("TESTWALK_TEST_TIER");

    /// <summary>The tier's report directory.</summary>
    public static string Reports => Required("TESTWALK_TEST_REPORTS");

    /// <summary>The file route records are appended to (<see cref="RouteTimer"/>).</summary>
    public static string Routes => Required("TESTWALK_TEST_ROUTES");

    /// <summary>The run's app role: what the app under test connects as, holding only the grants the migrations made.</summary>
    public static string AppConnectionString =>
        ConnectionString("TESTWALK_TEST_PG_APP_USER", "TESTWALK_TEST_PG_APP_PASSWORD");

    /// <summary>The run's owner role, owning every object the migrations made: the tests' arrange-and-assert seam.</summary>
    public static string OwnerConnectionString =>
        ConnectionString("TESTWALK_TEST_PG_OWNER_USER", "TESTWALK_TEST_PG_OWNER_PASSWORD");

    public static string OidcIssuer => Required("TESTWALK_TEST_OIDC_ISSUER");

    public static string OidcClientId => Required("TESTWALK_TEST_OIDC_CLIENT_ID");

    public static string OidcClientSecret => Required("TESTWALK_TEST_OIDC_CLIENT_SECRET");

    /// <summary>The realm's users by the name the project's realm export gives them.</summary>
    public static IReadOnlyDictionary<string, OidcUser> OidcUsers => ParseUsers(Required("TESTWALK_TEST_OIDC_USERS"));

    /// <summary>The warm server's base URL.</summary>
    public static Uri AppUrl =>
        Uri.TryCreate(Required("TESTWALK_TEST_APP_URL"), UriKind.Absolute, out var url)
            ? url
            : throw new InvalidOperationException("TESTWALK_TEST_APP_URL is not an absolute URL");

    /// <summary>The value of <paramref name="name"/>; missing or empty throws naming it.</summary>
    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"{name} is not set: run the tests through `testwalk`, with a tier that needs the service it belongs to");

    private static readonly JsonSerializerOptions UsersJson = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private static IReadOnlyDictionary<string, OidcUser> ParseUsers(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, OidcUser>>(json, UsersJson)
                ?? throw new InvalidOperationException("TESTWALK_TEST_OIDC_USERS is null, not {name: {username, password, subject}}");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException($"TESTWALK_TEST_OIDC_USERS is not {{name: {{username, password, subject}}}}: {e.Message}", e);
        }
    }

    // DbConnectionStringBuilder quotes a value holding ';', '=' or quotes the way Npgsql reads it back.
    private static string ConnectionString(string userVariable, string passwordVariable)
    {
        var port = Required("TESTWALK_TEST_PG_PORT");
        if (!int.TryParse(port, out _)) throw new InvalidOperationException("TESTWALK_TEST_PG_PORT is not a port number");
        return new DbConnectionStringBuilder
        {
            ["Host"] = Required("TESTWALK_TEST_PG_HOST"),
            ["Port"] = port,
            ["Database"] = Required("TESTWALK_TEST_PG_DATABASE"),
            ["Username"] = Required(userVariable),
            ["Password"] = Required(passwordVariable),
        }.ConnectionString;
    }
}
