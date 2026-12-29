namespace Testwalk.Tests;

/// <summary>
/// samples/jobqueue, the Go example: its unit tests pass, the model's refusals find the late ack, the documented
/// one-line fix makes every scenario pass, and the README and the docs page quote the runs as they are.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class JobqueueSampleTests
{
    private const string Red = "statewalk run models/jobqueue.kdl: 30 passed, 4 failed, 0 not checked";
    private const string Green = "statewalk run models/jobqueue.kdl: 34 passed, 0 failed, 0 not checked";
    private const string Path = "enqueue on j1 as svc → lease on w1 as svc → expire on j1 as svc → lease on w2 as svc → ack on w1 as svc";

    [Fact]
    public async Task A_lapsed_worker_s_ack_is_accepted_and_every_failure_says_so()
    {
        using var sample = new SampleGround("jobqueue");

        var run = await sample.RunAsync([], ExampleSamples.Caches());

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.StartsWith("unit  7 tests", StringComparison.Ordinal) && l.EndsWith("ok", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.Contains(Red, StringComparison.Ordinal));
        Assert.Equal(4, run.Of("fail").Length);
        Assert.All(run.Of("fail"), e => Assert.Matches(@"accepted-forbidden: the product performed ack on w[12] as svc, which the model forbids \(state: w[12] is Lapsed",
            e.GetProperty("message").GetString()));
        Assert.Contains(run.Of("fail"), e => e.GetProperty("message").GetString()!.Contains(Path, StringComparison.Ordinal));
        ExampleSamples.Quoted("jobqueue", Red);
        ExampleSamples.Quoted("jobqueue", Path);
    }

    [Fact]
    public async Task The_documented_one_line_fix_makes_every_scenario_pass()
    {
        using var sample = new SampleGround("jobqueue");
        ExampleSamples.Fix(sample, "queue/queue.go",
            "if j.state != leased || !q.now().Before(j.expires) {",
            "if j.state != leased || j.lease != l.ID || !q.now().Before(j.expires) {");

        var run = await sample.RunAsync([], ExampleSamples.Caches());

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains(Green, StringComparison.Ordinal));
        ExampleSamples.Quoted("jobqueue", Green);
    }

    [Fact]
    public async Task The_committed_diagram_is_the_one_the_model_draws()
    {
        using var sample = new SampleGround("jobqueue");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  statewalk \"check\" \"models/jobqueue.kdl\" \"--out\" \"drawn\"\n}\n" + SampleGround.DrivenElsewhere("models/jobqueue.kdl"));

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal(File.ReadAllText(System.IO.Path.Combine(sample.Repo, "drawn", "jobqueue.mmd")),
            File.ReadAllText(System.IO.Path.Combine(sample.Repo, "models", "jobqueue.mmd")));
    }
}
