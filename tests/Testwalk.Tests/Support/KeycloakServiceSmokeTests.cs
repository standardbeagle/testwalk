using System.Text.Json.Nodes;
using Testwalk.Engine;
using Testwalk.Runs;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// <c>worktrack test services up</c>'s Keycloak path, once, on a throwaway Keycloak of its own:
/// Keycloak's <c>start-dev</c> builds itself on the first start, 37 to 64 s on a dev machine, which is
/// the smoke tier's to spend. The integration tests run on the host's shared Keycloak.
/// </summary>
[Trait("Tier", "Smoke")]
[Trait("Service", "keycloak")]
public sealed class KeycloakServiceSmokeTests(KeycloakServiceFixture services) : IClassFixture<KeycloakServiceFixture>, IDisposable
{
    /// <summary>A test's own bound (xunit makes the class once per test): one that hangs fails, saying what docker was asked, well before the job's limit.</summary>
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromMinutes(10));

    public void Dispose() => _deadline.Dispose();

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

    // Keycloak's JVM settings are its environment, fixed at creation; the label says which ones a container has.
    [Fact]
    public async Task A_keycloak_carries_this_build_s_heap_and_settings_label_and_up_again_keeps_it()
    {
        var keycloak = services.Keycloak;
        var digest = HostServiceImage.All.Single(i => i.Kind == HostServiceKind.Keycloak).ConfigDigest;
        var id = await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", keycloak.Container], null, _deadline.Token);
        var label = $"{{{{index .Config.Labels \"{HostServiceImage.ConfigLabel}\"}}}}";
        Assert.Equal(digest, (await Docker.RunAsync(["container", "inspect", "-f", label, keycloak.Container], null, _deadline.Token)).Trim());

        // testwalk up to 0.5.0, on the same host, removes a Keycloak without its own digest under either label.
        var earlier = $"{{{{index .Config.Labels \"{HostServiceImage.EarlierConfigLabel}\"}}}}";
        Assert.Equal("a9742349f38567b9", (await Docker.RunAsync(["container", "inspect", "-f", earlier, keycloak.Container], null, _deadline.Token)).Trim());

        var again = await services.RunServices("up");

        Assert.True(again.Exit == 0, again.ToString());
        Assert.Equal(id, await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", keycloak.Container], null, _deadline.Token));
        var env = await Docker.RunAsync(["container", "inspect", "-f", "{{range .Config.Env}}{{println .}}{{end}}", keycloak.Container], null, _deadline.Token);
        Assert.Contains("JAVA_OPTS_KC_HEAP=-Xms256m -Xmx1024m", env);
    }

    // Keycloak imports a provider from an https issuer only when it trusts its certificate: its own realm is such an issuer, with the
    // container on no network at all, and stops being one when the authority is taken out.
    [Fact]
    public async Task Keycloak_imports_a_run_s_realm_as_its_own_https_provider_with_no_network_and_refuses_it_without_the_authority()
    {
        var container = services.Keycloak.Container;
        using var ground = RunnerGround.Create(HeldRealmRun.PlanWithTier);
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), services.Services);
        ground.Write("tests/realm.json", RealmExports.App().ToJsonString());
        ground.Cases("auth", "a passed 0.01");
        ground.HoldTier("auth");
        var held = await ground.UntilHeld("auth", HostServicesFixture.Run(ground));
        var issuer = held.Env["TESTWALK_TEST_OIDC_HTTPS_ISSUER"];
        var realm = $"wtt-{held.Env["TESTWALK_TEST_RUN"]}";
        RunnerOutput run;
        try
        {
            await Docker.RunAsync(["network", "disconnect", "bridge", container], null, _deadline.Token);
            try
            {
                Assert.Equal("0", (await Docker.RunAsync(["container", "inspect", "-f", "{{len .NetworkSettings.Networks}}", container], null, _deadline.Token)).Trim());

                var imported = JsonNode.Parse(await Import(container, realm, issuer, _deadline.Token))!;

                Assert.Equal(issuer, (string?)imported["issuer"]);
                Assert.Equal($"{issuer}/protocol/openid-connect/token", (string?)imported["tokenUrl"]);
            }
            finally
            {
                using var reconnect = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                await Docker.RunAsync(["network", "connect", "bridge", container], null, reconnect.Token);
            }
        }
        finally
        {
            run = await held.Release();
        }
        Assert.True(run.Exit == 0, run.ToString());

        // After the run: a restart can take longer than the 60 s a run has. The import is of master, the run's realm being gone.
        await Docker.RunAsync(["exec", "-u", "0", container, "rm", KeycloakTls.AuthorityPath], null, _deadline.Token);
        await Docker.RunAsync(["restart", container], null, _deadline.Token);
        await Docker.WaitHealthyAsync(container, _deadline.Token);

        await Assert.ThrowsAsync<DockerException>(() => Import(container, "master", issuer.Replace(realm, "master", StringComparison.Ordinal), _deadline.Token));
        Assert.Contains("PKIX path building failed", await Docker.RunAsync(["logs", container], null, _deadline.Token));
    }

    // Asked inside the container, which needs no network, with the admin password its environment holds.
    private static Task<string> Import(string container, string realm, string issuer, CancellationToken ct) => Docker.RunAsync(
        ["exec", container, "bash", "-c", """
            cli=/opt/keycloak/bin/kcadm.sh
            $cli config credentials --server http://localhost:8080 --realm master --user "$KC_BOOTSTRAP_ADMIN_USERNAME" --password "$KC_BOOTSTRAP_ADMIN_PASSWORD" 2>/dev/null || exit 9
            $cli create identity-provider/import-config -r "$1" -o -b "{\"providerId\":\"oidc\",\"fromUrl\":\"$2/.well-known/openid-configuration\"}"
            """, "import", realm, issuer], null, ct);

    [Fact]
    public async Task The_private_key_is_readable_by_keycloak_alone_and_443_is_not_published()
    {
        var container = services.Keycloak.Container;

        Assert.Equal("400 1000", (await Docker.RunAsync(["exec", container, "stat", "-c", "%a %u", KeycloakTls.KeyPath], null, _deadline.Token)).Trim());
        Assert.Equal("8080/tcp", (await Docker.RunAsync(["container", "inspect", "-f", "{{range $port, $_ := .HostConfig.PortBindings}}{{$port}}{{end}}", container], null, _deadline.Token)).Trim());
        Assert.DoesNotContain("PRIVATE KEY", services.Up.Stdout + services.Up.Stderr);
        Assert.DoesNotContain("PRIVATE KEY", await Docker.RunAsync(["container", "inspect", container], null, _deadline.Token));
    }

    // Between its creation and its certificate a Keycloak is not whole: a run that needs it does not start it, and the next `up` makes it again.
    [Fact]
    public async Task A_container_that_never_started_is_absent_to_a_run()
    {
        var half = services.Keycloak with { Container = $"{services.Prefix}half-kc26" };
        var image = HostServiceImage.All.Single(i => i.Kind == HostServiceKind.Keycloak).Image;
        try
        {
            await Docker.RunAsync(["create", "--name", half.Container, "--label", TmanRunLabel.For(Environment.GetEnvironmentVariable("TMAN_RUN_ID")),
                "--memory", "64m", "--memory-swap", "64m", image], null, _deadline.Token);

            using var lease = new ServiceLease(Docker, ServiceLease.DirectoryUnder(services.Home), [half.Container], TimeSpan.Zero);
            var (started, absent) = await ServicesCommand.StartStoppedAsync(Docker, lease, [half], _deadline.Token);

            Assert.Empty(started);
            Assert.Equal<string>([half.Container], absent);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await Docker.RunAsync(["rm", "-f", "-v", half.Container], null, cleanup.Token);
        }
    }

    // Making a Keycloak again takes the realms of every run on it along, so `up` leaves that to the host's owner. A
    // stand-in that is never healthy: what `up` does with it is decided before it waits.
    [Fact]
    public async Task Up_keeps_a_keycloak_made_with_other_settings_and_says_how_to_make_it_again()
    {
        using var ground = RunnerGround.Create(HeldRealmRun.PlanWithTier);
        var old = services.Keycloak with { Container = $"{services.Prefix}old-kc26", Port = 1 };
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), [old]);
        var image = HostServiceImage.All.Single(i => i.Kind == HostServiceKind.Keycloak).Image;
        try
        {
            var id = await Docker.RunAsync(["run", "-d", "--name", old.Container, "--label", TmanRunLabel.For(Environment.GetEnvironmentVariable("TMAN_RUN_ID")),
                "--memory", "64m", "--memory-swap", "64m", "--health-cmd", "false", "--health-interval", "1s", "--health-retries", "1", "--entrypoint", "sleep", image, "600"], null, _deadline.Token);

            var up = await ground.Run("services", "up");

            Assert.Contains($"{old.Container} was made with other settings than this build's", up.Stderr);
            Assert.Contains($"`docker rm -f -v {old.Container}` and `testwalk services up`", up.Stderr);
            Assert.Contains($"{old.Container}: kept", up.Stdout);
            Assert.Equal(id.Trim(), (await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", old.Container], null, _deadline.Token)).Trim());
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await Docker.RunAsync(["rm", "-f", "-v", old.Container], null, cleanup.Token);
        }
    }
}
