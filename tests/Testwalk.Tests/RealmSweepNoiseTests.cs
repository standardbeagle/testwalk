using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// The stale-realm sweep only where Keycloak is expected: a run of a project that uses none never asks a host's
/// Keycloak (which may be stopped, so the ask is a "Connection refused" the run's reader mistakes for a fault), and an
/// explicit reap that cannot reach one says what to do.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class RealmSweepNoiseTests
{
    private static void UnreachableKeycloak(SampleGround sample) =>
        // A Keycloak the host's file names but nothing listens on: port 9 (discard) on loopback refuses.
        HostServicesFile.Write(HostServicesFile.PathUnder(sample.Home),
            [new HostService(HostServiceKind.Keycloak, "26", "testwalk-test-kc26", 9, "admin", "an-admin-password-never-used")]);

    [Fact]
    public async Task A_run_that_uses_no_Keycloak_never_sweeps_realms_or_warns()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"check\" \"lamp.kdl\"\n}\n" + SampleGround.DrivenElsewhere("lamp.kdl"));
        UnreachableKeycloak(sample);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.DoesNotContain(run.Lines, l => l.Contains("realm", StringComparison.OrdinalIgnoreCase) || l.Contains("Connection refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_reap_that_cannot_reach_Keycloak_says_what_to_do()
    {
        using var sample = new SampleGround("models");
        UnreachableKeycloak(sample);

        var run = await sample.RunAsync(["reap"]);

        var line = Assert.Single(run.Lines, l => l.Contains("Keycloak", StringComparison.Ordinal));
        Assert.Contains("127.0.0.1:9", line);
        Assert.Contains("testwalk services up", line);
    }
}
