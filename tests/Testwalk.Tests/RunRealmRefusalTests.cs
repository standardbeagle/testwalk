using System.Text.Json.Nodes;
using Testwalk.Reports;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// Realm exports the runner refuses rather than guess about, end to end through the CLI. Each is
/// refused while the export is read, before Keycloak is asked anything, so the host's file names a
/// Keycloak on a free loopback port (<c>LoopbackPort.Pick</c>), which refuses at once, and no container is needed. (A
/// fixed low port is no such port: one host's firewall drops connections to port 1 rather than
/// refusing them, and another has something listening there.)
/// </summary>
[Trait("Tier", "Integration")]
public sealed class RunRealmRefusalTests
{
    private static async Task<RunnerOutput> Run(JsonObject realm)
    {
        using var ground = RunnerGround.Create("keycloak \"26\" {\n  realm \"tests/realm.json\"\n}\n" + RunnerGround.Tier("auth", "  needs \"keycloak\"\n"));
        ground.Write("tests/realm.json", realm.ToJsonString());
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home),
            [new HostService(HostServiceKind.Keycloak, "26", AbsentContainer, ClosedPort(), "admin", "an-admin-password-never-used")]);
        var run = await ground.Run();
        Assert.False(ground.Exists("argv-auth.txt"), "a tier ran on a realm the runner refused");
        return run;
    }

    // A container name docker has nowhere, so the command starts nothing (a host once held a leaked container named "unused").
    private static readonly string AbsentContainer = $"wtt-absent-{Guid.NewGuid():N}";

    // A free loopback port outside the ephemeral range, which nothing else is handed meanwhile: nothing listens, so a connection is refused.
    private static int ClosedPort() => Testwalk.Runs.LoopbackPort.Pick();

    [Fact]
    public async Task Two_confidential_clients_of_the_project_s_own_are_refused()
    {
        var realm = RealmExports.App();
        realm["clients"]!.AsArray().Add(RealmExports.Client("reports", confidential: true, directGrant: true));

        var run = await Run(realm);

        Assert.Equal(CheckExitCodes.Unreadable, run.Exit);
        Assert.Contains("has two confidential clients, app and reports", run.Stdout);
    }

    [Fact]
    public async Task An_export_with_no_confidential_client_of_its_own_is_refused()
    {
        var realm = RealmExports.App();
        realm["clients"] = new JsonArray(RealmExports.Client("web", confidential: false, directGrant: true));

        var run = await Run(realm);

        Assert.Equal(CheckExitCodes.Unreadable, run.Exit);
        Assert.Contains("has no confidential client of its own", run.Stdout);
    }

    [Fact]
    public async Task A_confidential_client_without_direct_grants_is_refused()
    {
        var realm = RealmExports.App();
        realm["clients"] = new JsonArray(RealmExports.Client("app", confidential: true, directGrant: false));

        var run = await Run(realm);

        Assert.Equal(CheckExitCodes.Unreadable, run.Exit);
        Assert.Contains("client app does not enable direct access grants", run.Stdout);
    }

    // The export's ids are dropped, so a link from one component to another by id cannot survive.
    [Fact]
    public async Task A_component_linked_to_another_by_id_is_refused()
    {
        var realm = RealmExports.App();
        realm["components"]!["org.keycloak.keys.KeyProvider"]![0]!["parentId"] = "another-component-id";

        var run = await Run(realm);

        Assert.Equal(CheckExitCodes.Unreadable, run.Exit);
        Assert.Contains("links a component to its parent by id", run.Stdout);
    }
}
