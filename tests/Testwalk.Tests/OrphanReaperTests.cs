namespace Testwalk.Tests;

/// <summary>
/// The runner is a child subreaper, so a job its shell leaves behind is reparented to it. Killed, that job
/// must be reaped at once, not left a zombie until the teardown: a zombie's pid still answers
/// <c>kill(pid, 0)</c>, and a test that checks a job it killed is gone failed under testwalk while it
/// passed under its own tool (agnt's TestAwaitChildExitEndsWhenAJobOutlivesTheAgent).
/// </summary>
[Trait("Tier", "Integration")]
public sealed class OrphanReaperTests
{
    // The job's shell exits at once, so the job is orphaned and adopted by the runner; the tier then kills it
    // and passes only if the pid stops answering within five seconds.
    private const string Script = """
        sh -c 'sleep 600 >/dev/null 2>&1 & echo $! > job.pid'
        job=$(cat job.pid)
        kill -9 "$job"
        i=0
        while kill -0 "$job" 2>/dev/null; do
          i=$((i + 1))
          if [ "$i" -gt 100 ]; then echo "job $job is still there: $(cat /proc/$job/stat 2>/dev/null)" >&2; exit 1; fi
          sleep 0.05
        done
        """;

    [Fact]
    public async Task An_orphan_the_runner_adopted_is_reaped_when_it_is_killed()
    {
        using var sample = new SampleGround("models");
        sample.Write("orphan.sh", Script);
        sample.Write("testwalk.kdl", """
            tier "orphan" {
              run "sh" "orphan.sh"
              reports "none"
            }
            """);

        var run = await sample.RunAsync([], minutes: 2);

        Assert.True(run.Exit == 0, run.ToString());
    }
}
