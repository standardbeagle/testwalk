using Testwalk.Engine;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// <c>worktrack test services up</c>'s Keycloak path, once, on a throwaway Keycloak of its own:
/// Keycloak's <c>start-dev</c> builds itself on the first start, 37 to 64 s on a dev machine, which is
/// the smoke tier's to spend. The integration tests run on the host's shared Keycloak.
/// </summary>
[Trait("Tier", "Smoke")]
[Trait("Service", "keycloak")]
public sealed class KeycloakServiceSmokeTests(KeycloakServiceFixture services) : IClassFixture<KeycloakServiceFixture>
{
    private static readonly DockerCli Docker = DockerCli.Find(Environment.GetEnvironmentVariable("PATH"))
        ?? throw new InvalidOperationException("docker is not on PATH");

    [Fact]
    public async Task Up_makes_a_keycloak_whose_admin_login_answers_and_status_names_it_healthy()
    {
        var keycloak = services.Keycloak;

        Assert.Equal($"{services.Prefix}kc26", keycloak.Container);
        Assert.Contains($"{keycloak.Container}: created", services.Up.Stdout);
        Assert.Contains($"{keycloak.Container}: keycloak 26 healthy on 127.0.0.1:{keycloak.Port}, admin login checked", services.Up.Stdout);
        Assert.DoesNotContain(keycloak.AdminPassword, services.Up.Stdout + services.Up.Stderr);

        var status = await services.RunServices("status");

        Assert.True(status.Exit == 0, status.ToString());
        Assert.Equal($"{keycloak.Container}  keycloak 26  127.0.0.1:{keycloak.Port}  healthy", status.Stdout.Trim());
    }

    // Keycloak's JVM settings are its environment, fixed at creation: a container made without this build's is made
    // again by `up`, on the same port and admin password, and comes up healthy with them.
    [Fact]
    public async Task A_keycloak_carries_this_build_s_heap_and_settings_label_and_up_again_keeps_it()
    {
        var keycloak = services.Keycloak;
        var digest = HostServiceImage.All.Single(i => i.Kind == HostServiceKind.Keycloak).ConfigDigest;
        var id = await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", keycloak.Container], null, CancellationToken.None);
        var label = $"{{{{index .Config.Labels \"{HostServiceImage.ConfigLabel}\"}}}}";
        Assert.Equal(digest, (await Docker.RunAsync(["container", "inspect", "-f", label, keycloak.Container], null, CancellationToken.None)).Trim());

        var again = await services.RunServices("up");

        Assert.True(again.Exit == 0, again.ToString());
        Assert.Equal(id, await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", keycloak.Container], null, CancellationToken.None));
        var env = await Docker.RunAsync(["container", "inspect", "-f", "{{range .Config.Env}}{{println .}}{{end}}", keycloak.Container], null, CancellationToken.None);
        Assert.Contains("JAVA_OPTS_KC_HEAP=-Xms256m -Xmx1024m", env);
    }

}
