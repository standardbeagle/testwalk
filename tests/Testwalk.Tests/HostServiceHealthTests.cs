using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>
/// Docker's health probe is a `docker exec` per interval, whatever the service is doing: at one a
/// second the probes alone held an idle Postgres 18 at 32% of a core and the Keycloak at 26%
/// (the same images unprobed idled at 0.2% and 0.9%). Readiness is seen at
/// the start interval, inside the start period, so the steady interval can be long.
/// </summary>
[Trait("Tier", "Unit")]
public sealed class HostServiceHealthTests
{
    public static TheoryData<string> Services() => [.. HostServiceImage.All.Select(i => $"{i.Kind} {i.Major}")];

    [Theory]
    [MemberData(nameof(Services))]
    public void A_service_is_probed_every_30_seconds_once_started_and_at_most_every_second_while_starting(string service)
    {
        var image = HostServiceImage.All.Single(i => $"{i.Kind} {i.Major}" == service);

        Assert.Equal(TimeSpan.FromSeconds(30), Duration(Option(image, "--health-interval")));
        Assert.Contains("--health-start-period", image.HealthCheck);
        Assert.True(Duration(Option(image, "--health-start-interval")) <= TimeSpan.FromSeconds(1),
            $"{service}'s start interval is {Option(image, "--health-start-interval")}: readiness would be seen late");
    }

    private static string Option(HostServiceImage image, string name) =>
        image.HealthCheck.IndexOf(name) is >= 0 and var at ? image.HealthCheck[at + 1] : throw new Xunit.Sdk.XunitException($"no {name}");

    private static TimeSpan Duration(string docker) => docker switch
    {
        _ when docker.EndsWith("ms", StringComparison.Ordinal) => TimeSpan.FromMilliseconds(int.Parse(docker[..^2], System.Globalization.CultureInfo.InvariantCulture)),
        _ when docker.EndsWith('s') => TimeSpan.FromSeconds(int.Parse(docker[..^1], System.Globalization.CultureInfo.InvariantCulture)),
        _ => throw new Xunit.Sdk.XunitException($"'{docker}' is not a duration this test reads"),
    };
}
