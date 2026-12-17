using Testwalk.Engine;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class RunValuesTests
{
    [Fact]
    public void A_tier_gets_every_placeholder_but_only_the_variables_of_the_services_it_needs()
    {
        var values = new RunValues([]);
        values.Provide(TestService.Serve, new Dictionary<string, string> { ["app.port"] = "4000" },
            new Dictionary<string, string> { ["WORKTRACK_TEST_APP_URL"] = "http://127.0.0.1:4000" });

        Assert.Equal("4000", values.Placeholders("/r")["app.port"]);
        Assert.Equal("/r", values.Placeholders("/r")["reports"]);
        Assert.False(values.Placeholders(null).ContainsKey("reports"));
        Assert.Empty(values.Variables([]));
        Assert.Equal("http://127.0.0.1:4000", values.Variables([TestService.Serve])["WORKTRACK_TEST_APP_URL"]);
        Assert.True(values.Provides(TestService.Serve));
        Assert.False(values.Provides(TestService.Postgres));
    }

    // Reaching a service's variables before it is up, or providing it twice, is a runner bug, not a project's.
    [Fact]
    public void A_service_needed_before_it_is_up_or_provided_twice_is_a_bug()
    {
        var values = new RunValues([]);
        Assert.Throws<InvalidOperationException>(() => values.Variables([TestService.Postgres]));

        values.Provide(TestService.Serve, new Dictionary<string, string>(), new Dictionary<string, string>());
        Assert.Throws<InvalidOperationException>(() =>
            values.Provide(TestService.Serve, new Dictionary<string, string>(), new Dictionary<string, string>()));
    }

    // The Postgres and Keycloak setups run side by side and both hold secrets and provide values:
    // a secret lost to a racing write is one the credentials scan never looks for.
    [Fact]
    public void Secrets_and_services_added_from_racing_threads_are_all_kept()
    {
        const int Writers = 8, Each = 250;
        var values = new RunValues([]);
        using var start = new Barrier(Writers);
        var services = new[] { TestService.Postgres, TestService.Keycloak };
        // Threads of their own, so the barrier never waits on the pool to grow.
        // A throw on a thread of its own would end the test host, so each is kept and asserted on.
        var thrown = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var writers = Enumerable.Range(0, Writers).Select(w => new Thread(() =>
        {
            try
            {
                start.SignalAndWait();
                if (w < services.Length)
                    values.Provide(services[w], new Dictionary<string, string> { [$"s{w}.port"] = "1" }, new Dictionary<string, string> { [$"S{w}"] = "1" });
                for (var i = 0; i < Each; i++) values.Hold(new RunSecret($"s{w}.{i}", $"a-long-enough-secret-{w}-{i}"));
            }
            catch (Exception e)
            {
                thrown.Enqueue(e);
            }
        })).ToArray();
        foreach (var writer in writers) writer.Start();
        foreach (var writer in writers) writer.Join();

        Assert.Empty(thrown);
        Assert.Equal(Writers * Each, values.Secrets.Select(s => s.Name).Distinct().Count());
        Assert.Equal(2, values.Variables(services).Count);
        Assert.True(values.Placeholders(null).ContainsKey("s0.port") && values.Placeholders(null).ContainsKey("s1.port"));
    }

    // A short value would match ordinary text and accuse innocent files; an escapable one would hide in a report.
    [Fact]
    public void A_secret_too_short_or_escapable_to_scan_for_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => new RunValues([new RunSecret("pg.app_password", "short")]));

        var values = new RunValues([new RunSecret("admin", "a-long-enough-secret")]);
        Assert.Equal("admin", Assert.Single(values.Secrets).Name);

        // '+' is \u002B in JSON and '&' is &amp; in XML: a report would hold bytes the scan never looks for.
        Assert.Contains("holds a character a report may escape", Assert.Throws<InvalidOperationException>(
            () => values.Hold(new RunSecret("oidc.client_secret", "abc+def&ghi-0123"))).Message);
    }
}
