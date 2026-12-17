namespace Testwalk.Tests;

/// <summary>
/// samples/checkout-retry, the TLC-only example: TLC keeps finding the first client's double charge, finds the
/// fixed client's one, the documented one-line fix leaves only the expected one, and the docs quote the runs as
/// they are. Needs docker.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class CheckoutRetrySampleTests
{
    private const string Pinned = "models  tlc Checkout.tla: 1 passed, 0 failed, 0 not checked (found as expected: invariant ChargedAtMostOnce is violated)";
    private const string Red = "FAIL models tlc Checkout.tla (fixed.cfg): invariant ChargedAtMostOnce is violated, shortest trace of 6 states:";
    private const string Trace = "4. Check: seen={} sent=2 phase=<<\"checked\", \"checked\">> client=\"waiting\" charges=0;";
    private const string Green = "models  tlc Checkout.tla: 1 passed, 0 failed, 0 not checked (37 distinct states, no error)";

    [Fact]
    public async Task The_fixed_client_still_charges_twice_when_its_retry_overlaps_the_first_request()
    {
        using var sample = new SampleGround("checkout-retry");
        ExampleSamples.ShareTlaTools(sample);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Equal(Pinned, ExampleSamples.Line(run, "found as expected"));
        Assert.StartsWith(Red, ExampleSamples.Line(run, "FAIL models tlc Checkout.tla (fixed.cfg)"), StringComparison.Ordinal);
        var failed = Assert.Single(run.Of("fail"));
        Assert.Contains(Trace, failed.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("charges=2", failed.GetProperty("message").GetString(), StringComparison.Ordinal);
        ExampleSamples.Quoted("checkout-retry", Pinned);
        ExampleSamples.Quoted("checkout-retry", Red);
        ExampleSamples.Quoted("checkout-retry", Trace);
    }

    [Fact]
    public async Task The_documented_one_line_fix_passes_and_the_first_client_stays_found()
    {
        using var sample = new SampleGround("checkout-retry");
        ExampleSamples.ShareTlaTools(sample);
        ExampleSamples.Fix(sample, "Checkout.tla", "    /\\ UNCHANGED seen\n", "    /\\ seen' = seen \\cup {KeyOf(t)}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal(Pinned, ExampleSamples.Line(run, "found as expected"));
        Assert.Equal(Green, ExampleSamples.Line(run, "distinct states, no error"));
        ExampleSamples.Quoted("checkout-retry", Green);
    }
}
