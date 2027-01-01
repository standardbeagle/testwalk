using System.Globalization;
using System.Text.Json;
using Testwalk.Reports;
using Testwalk.Engine;
using Testwalk.Runs;
using Testwalk.ServiceLeases;

namespace Testwalk.Tests;

/// <summary>
/// The built <c>testwalk</c>, however its run ends, has the test service it started stopped one grace period later. The database is
/// made on the host's shared Postgres; the container the run starts, and its watcher stops, is a stand-in for docker's.
/// What overlapping runs, kills and services started by hand do to each other is models/service-lease.kdl (<see cref="ServiceLeaseModelTests"/>).
/// </summary>
[Trait("Tier", "Integration")]
[Trait("Service", "postgres")]
public sealed class ServiceLeaseTests
{
    [Theory]
    [InlineData("passes")]
    [InlineData("fails")]
    [InlineData("is stopped")]
    [InlineData("is killed")]
    public async Task A_run_that_ends_has_the_service_it_started_stopped_after_the_grace_period(string how)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var docker = new FakeDocker();
        using var ground = await PostgresGround.Create("service-lease", "one");
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), [await SharedTestServices.Postgres() with { Container = FakeDocker.Container }]);
        if (how == "fails") ground.Cases("db", "a failed 0.01");
        var held = how is "is stopped" or "is killed";
        if (held) ground.HoldTier("db");

        await using var run = WorktrackProcess.Start("testwalk", [], new Dictionary<string, string>
        {
            ["HOME"] = ground.Home,
            ["PATH"] = docker.Bin + ":" + Environment.GetEnvironmentVariable("PATH"),
            ["TESTWALK_TMAN"] = "off",
        }, ground.Repo);
        if (held)
        {
            // Opening the FIFO waits for the tier to write that it runs.
            Assert.Equal("running\n", await File.ReadAllTextAsync(Path.Combine(ground.Repo, "running-db.fifo"), deadline.Token));
            Assert.True(docker.Running, "the run did not start its service");
            run.SignalAlone(how == "is killed" ? ProcFs.SigKill : ProcFs.SigTerm);
        }
        var exit = await run.Exited(deadline.Token);

        Assert.True(how == "passes" ? exit == 0 : exit != 0, run.Tail());
        Assert.Contains(run.Lines, l => l.Contains($"started {FakeDocker.Container}, which was stopped", StringComparison.Ordinal));
        var watcher = Assert.Single(docker.Watchers());
        var grace = await LeaseWatchers.UntilInGraceAsync(watcher);
        Assert.Equal(["sleep", ServiceLease.Grace.TotalSeconds.ToString(CultureInfo.InvariantCulture)], ProcFs.Arguments(grace.Pid));
        Assert.True(docker.Running, "the service was stopped before the grace period was over");

        await LeaseWatchers.EndGraceAsync(watcher);

        Assert.False(docker.Running, "the service outlived the last run that used it");
        // What a killed run left is the next one's to reap.
        if (how == "is killed") await ground.Run("reap");
    }

    // The container has the 2 CPUs earlier versions gave it, on a machine of 32 cores, and 900 slices behind it that are not this run's.
    [Theory]
    [InlineData(1100, 11, false)]
    [InlineData(1000, 12, true)]
    public async Task A_run_raises_the_service_s_cpu_limit_and_says_when_it_was_throttled_in_over_a_tenth_of_its_slices(int periods, int throttled, bool says)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var docker = new FakeDocker();
        docker.Slices(900, 1);
        using var ground = await PostgresGround.Create("service-cpu", "one");
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), [await SharedTestServices.Postgres() with { Container = FakeDocker.Container }]);
        ground.Write("tests.sh", $"echo {periods} > '{docker.SlicesFile("periods")}'\necho {throttled} > '{docker.SlicesFile("throttled")}'\n" + ground.Read("tests.sh"));

        await using var run = WorktrackProcess.Start("testwalk", [], new Dictionary<string, string>
        {
            ["HOME"] = ground.Home,
            ["PATH"] = docker.Bin + ":" + Environment.GetEnvironmentVariable("PATH"),
            ["TESTWALK_TMAN"] = "off",
            [TestRun.ReportsVariable] = ground.Caller,
        }, ground.Repo);
        var exit = await run.Exited(deadline.Token);

        Assert.True(exit == 0, run.Tail());
        Assert.Equal(8, docker.Cpus);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(ground.Caller, TestRun.SummaryFile), deadline.Token));
        string[] warnings = summary.RootElement.TryGetProperty("warnings", out var all) ? [.. all.EnumerateArray().Select(w => w.GetString()!)] : [];
        var warned = $"{FakeDocker.Container} was throttled in 11% of its time slices during this run";
        Assert.Equal(says, warnings.Any(w => w.StartsWith(warned, StringComparison.Ordinal)));
        Assert.Equal(says, run.Lines.Any(l => l.Contains(warned, StringComparison.Ordinal)));
        Assert.Equal(says, run.Lines.Any(l => l.Contains("was throttled", StringComparison.Ordinal)));
    }

    // A stop takes seconds: a run that comes meanwhile waits for it, and then starts the service again.
    [Fact]
    public async Task A_run_waits_while_another_has_the_service_s_users_in_hand()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var docker = new FakeDocker();
        var leases = Path.Combine(docker.Bin, "leases");
        Directory.CreateDirectory(leases);
        using var lease = new ServiceLease(docker.Cli, leases, [FakeDocker.Container]);

        Task<bool?> start;
        using (new FileStream(Path.Combine(leases, FakeDocker.Container + ".json"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            start = lease.StartAsync(FakeDocker.Container, deadline.Token);
            await Task.Delay(300, deadline.Token);
            Assert.False(start.IsCompleted, "the run did not wait");
            Assert.False(docker.Running);
        }

        Assert.True(await start);
        Assert.True(docker.Running);
    }

    // What clears up after a command sends its leftovers a SIGTERM and soon kills them: there is no grace period left to wait.
    [Fact]
    public async Task A_watcher_told_to_stop_waits_for_its_run_and_not_for_the_grace_period()
    {
        using var docker = new FakeDocker();
        using var lease = new ServiceLease(docker.Cli, Path.Combine(docker.Bin, "leases"), [FakeDocker.Container]);
        await lease.StartAsync(FakeDocker.Container, CancellationToken.None);
        var watcher = Assert.Single(docker.Watchers());

        foreach (var process in ProcFs.Descendants(watcher.Pid, watcher.Pid).Append(watcher)) ProcFs.Signal(process.Pid, ProcFs.SigTerm);
        await Task.Delay(300);
        var whileUsed = (LeaseWatchers.Lives(watcher), docker.Running);
        lease.Dispose();
        await LeaseWatchers.UntilGoneAsync(watcher);

        Assert.Equal((true, true), whileUsed);
        Assert.False(docker.Running);
    }

    // Only the pipe's end is the run's end: what the watcher reads it with may be killed as any process may.
    [Fact]
    public async Task A_watcher_whose_reader_is_killed_goes_on_waiting_for_its_run()
    {
        using var docker = new FakeDocker();
        using var lease = new ServiceLease(docker.Cli, Path.Combine(docker.Bin, "leases"), [FakeDocker.Container], TimeSpan.Zero);
        await lease.StartAsync(FakeDocker.Container, CancellationToken.None);
        var watcher = Assert.Single(docker.Watchers());

        foreach (var reader in ProcFs.Descendants(watcher.Pid, watcher.Pid)) ProcFs.Signal(reader.Pid, ProcFs.SigKill);
        await Task.Delay(2000);
        var whileUsed = (LeaseWatchers.Lives(watcher), docker.Running);
        lease.Dispose();
        await LeaseWatchers.UntilGoneAsync(watcher);

        Assert.Equal((true, true), whileUsed);
        Assert.False(docker.Running);
    }

    // docker goes on with a start whose caller is gone, so the run notes it as its own before it stops.
    [Fact]
    public async Task A_run_stopped_while_its_service_starts_has_it_stopped_too()
    {
        using var stop = new CancellationTokenSource();
        using var docker = new FakeDocker();
        await File.WriteAllTextAsync(Path.Combine(docker.Bin, "slow"), "");
        using var lease = new ServiceLease(docker.Cli, Path.Combine(docker.Bin, "leases"), [FakeDocker.Container]);

        var start = lease.StartAsync(FakeDocker.Container, stop.Token);
        while (!File.Exists(Path.Combine(docker.Bin, "starting"))) await Task.Delay(10);
        await stop.CancelAsync();
        Assert.True(await start);
        Assert.True(docker.Running);
        var watcher = Assert.Single(docker.Watchers());
        lease.Dispose();
        await LeaseWatchers.EndGraceAsync(watcher);

        Assert.False(docker.Running);
    }

    // The runs and test hosts around a run kill what carries their marks, and a watcher is there for when they do.
    [Fact]
    public async Task A_watcher_carries_no_mark_of_the_run_it_outlives()
    {
        using var docker = new FakeDocker();
        using var lease = new ServiceLease(docker.Cli, Path.Combine(docker.Bin, "leases"), [FakeDocker.Container]);
        await lease.StartAsync(FakeDocker.Container, CancellationToken.None);

        var names = (await File.ReadAllTextAsync($"/proc/{Assert.Single(docker.Watchers()).Pid}/environ")).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split('=')[0]).ToArray();

        Assert.Contains("PATH", names);
        // PWD is the shell's own.
        Assert.DoesNotContain(names, n => n is not ("PATH" or "HOME" or "XDG_RUNTIME_DIR" or "PWD")
            && !n.StartsWith("DOCKER_", StringComparison.Ordinal) && !n.StartsWith("DOTNET_ROOT", StringComparison.Ordinal));
    }
}
