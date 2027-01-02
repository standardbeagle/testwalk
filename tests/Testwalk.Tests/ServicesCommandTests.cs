using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Engine;
using Testwalk.ServiceLeases;

namespace Testwalk.Tests;

/// <summary>
/// <c>worktrack test services up | status</c> against a throwaway Postgres of this class's own,
/// which the fixture made with <c>up</c> itself (a Postgres is up in seconds): what the container
/// and the file are, and that running <c>up</c> again changes neither. Keycloak's creation, about a
/// minute, is the smoke tier's (<c>KeycloakServiceSmokeTests</c>).
/// </summary>
[Trait("Tier", "Integration")]
[Trait("Service", "postgres")]
public sealed class ServicesCommandTests(PostgresServiceFixture services) : IClassFixture<PostgresServiceFixture>
{
    private static readonly DockerCli Docker = DockerCli.Find(Environment.GetEnvironmentVariable("PATH"))
        ?? throw new InvalidOperationException("these tests run docker");

    [Fact]
    [SupportedOSPlatform("linux")]
    public void Up_writes_a_private_file_and_never_prints_the_admin_password()
    {
        var pg = services.Postgres;

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(services.File));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(services.File)!));
        Assert.Equal($"{services.Prefix}pg18", pg.Container);
        Assert.Equal(64, pg.AdminPassword.Length);
        Assert.DoesNotContain(pg.AdminPassword, services.Up.Stdout + services.Up.Stderr);
        Assert.Contains($"{pg.Container}: created", services.Up.Stdout);
        Assert.Contains("admin login checked", services.Up.Stdout);
    }

    [Fact]
    public async Task The_container_binds_loopback_with_caps_and_has_no_restart_policy()
    {
        var pg = services.Postgres;

        var shape = (await Docker.RunAsync(["container", "inspect", "-f",
            "{{.HostConfig.RestartPolicy.Name}} {{.HostConfig.NanoCpus}} {{.HostConfig.Memory}} {{(index (index .HostConfig.PortBindings \"5432/tcp\") 0).HostIp}} {{(index (index .HostConfig.PortBindings \"5432/tcp\") 0).HostPort}}",
            pg.Container], null, CancellationToken.None)).Trim();

        Assert.Equal($"no {ServiceCpu.LimitFor(await Docker.CoresAsync(CancellationToken.None))}000000000 2147483648 127.0.0.1 {pg.Port}", shape);
        var env = await Docker.RunAsync(["container", "inspect", "-f", "{{json .Config.Cmd}}", pg.Container], null, CancellationToken.None);
        Assert.DoesNotContain(pg.AdminPassword, env);
    }

    // Throwaway services are the run's that made them, so tman removes them once it is gone, even
    // when this test process dies before the fixture's end removes them.
    [Fact]
    public async Task A_throwaway_container_carries_the_making_tman_run()
    {
        var label = await Docker.RunAsync(["container", "inspect", "-f", $"{{{{index .Config.Labels \"{TmanRunLabel.Key}\"}}}}", services.Postgres.Container],
            null, CancellationToken.None);

        Assert.Equal(Environment.GetEnvironmentVariable("TMAN_RUN_ID") ?? "", label.Trim());
    }

    [Fact]
    public async Task Up_again_keeps_the_file_and_the_container()
    {
        var file = await File.ReadAllBytesAsync(services.File);
        var id = await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", services.Postgres.Container], null, CancellationToken.None);

        var again = await services.RunServices("up");

        Assert.True(again.Exit == 0, again.ToString());
        Assert.Contains($"{services.Postgres.Container}: kept", again.Stdout);
        Assert.Equal(file, await File.ReadAllBytesAsync(services.File));
        Assert.Equal(id, await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", services.Postgres.Container], null, CancellationToken.None));
    }

    // A cap raised in a later build reaches a container `up` keeps, in place: a Keycloak was OOM-killed under
    // the 2 GB cap it was made with long before.
    [Fact]
    public async Task Up_again_gives_a_kept_container_this_build_s_caps_without_restarting_it()
    {
        await Docker.RunAsync(["update", "--memory", "1g", "--memory-swap", "2g", services.Postgres.Container], null, CancellationToken.None);
        var started = await Docker.RunAsync(["container", "inspect", "-f", "{{.State.StartedAt}}", services.Postgres.Container], null, CancellationToken.None);

        var again = await services.RunServices("up");

        Assert.True(again.Exit == 0, again.ToString());
        Assert.Equal("2147483648", (await Docker.RunAsync(["container", "inspect", "-f", "{{.HostConfig.Memory}}", services.Postgres.Container], null, CancellationToken.None)).Trim());
        Assert.Equal(started, await Docker.RunAsync(["container", "inspect", "-f", "{{.State.StartedAt}}", services.Postgres.Container], null, CancellationToken.None));
    }

    // A project raises the shared container's memory for its runs; another project's `up` must not take it back under them.
    [Fact]
    public async Task Up_again_keeps_a_higher_memory_limit_and_says_so()
    {
        var container = services.Postgres.Container;
        await Docker.RunAsync(["update", "--memory", "3g", "--memory-swap", "3g", container], null, CancellationToken.None);
        try
        {
            var before = await MemoryAndStart();

            var again = await services.RunServices("up");

            Assert.True(again.Exit == 0, again.ToString());
            Assert.StartsWith("3221225472 3221225472 ", before);
            Assert.Equal(before, await MemoryAndStart());
            Assert.Contains($"{container}: kept, with its memory limit of 3072 MB", again.Stdout);
        }
        finally
        {
            // The other tests of this class expect the limit it was made with.
            await Docker.RunAsync(["update", "--memory", "2g", "--memory-swap", "2g", container], null, CancellationToken.None);
        }

        Task<string> MemoryAndStart() => Docker.RunAsync(
            ["container", "inspect", "-f", "{{.HostConfig.Memory}} {{.HostConfig.MemorySwap}} {{.State.StartedAt}}", container], null, CancellationToken.None);
    }

    // `up` and the start of a run both give a kept container the machine's limit, and neither lowers one an operator raised.
    [Theory]
    [InlineData("up")]
    [InlineData("a run")]
    public async Task A_kept_container_s_cpu_limit_is_raised_in_place_and_never_lowered_without_the_setting(string by)
    {
        var container = services.Postgres.Container;
        var cores = await Docker.CoresAsync(CancellationToken.None);
        var started = (await Docker.InspectAsync(container, CancellationToken.None))!.Value.StartedAt;

        Assert.Equal(ServiceCpu.LimitFor(cores), await After(from: 1, setting: null));
        Assert.Equal(cores, await After(from: cores, setting: null));
        Assert.Equal(1, await After(from: cores, setting: 1));
        Assert.Equal(started, (await Docker.InspectAsync(container, CancellationToken.None))!.Value.StartedAt);

        async Task<decimal> After(int from, int? setting)
        {
            await Docker.RunAsync(["update", "--cpus", $"{from}", container], null, CancellationToken.None);
            var service = services.Postgres with { Cpus = setting };
            if (by == "a run")
            {
                using var lease = Lease();
                await ServicesCommand.StartStoppedAsync(Docker, lease, [service], CancellationToken.None);
                return await Docker.CpuLimitAsync(container, CancellationToken.None);
            }
            HostServicesFile.Write(services.File, [service]);
            try
            {
                var up = await services.RunServices("up");
                Assert.True(up.Exit == 0, up.ToString());
                return await Docker.CpuLimitAsync(container, CancellationToken.None);
            }
            finally
            {
                HostServicesFile.Write(services.File, [services.Postgres]);
            }
        }
    }

    [Fact]
    public async Task Up_starts_a_stopped_container_rather_than_making_another()
    {
        await Docker.RunAsync(["stop", services.Postgres.Container], null, CancellationToken.None);

        var stopped = await services.RunServices("status");
        var up = await services.RunServices("up");
        var status = await services.RunServices("status");

        Assert.Equal(CheckExitCodes.Missing, stopped.Exit);
        Assert.Contains("exited", stopped.Stdout);
        Assert.True(up.Exit == 0, up.ToString());
        Assert.Contains("kept", up.Stdout);
        Assert.True(status.Exit == 0, status.ToString());
    }

    [Fact]
    public async Task Up_again_takes_the_restart_policy_off_a_kept_container()
    {
        await Docker.RunAsync(["update", "--restart", "unless-stopped", services.Postgres.Container], null, CancellationToken.None);

        var again = await services.RunServices("up");

        Assert.True(again.Exit == 0, again.ToString());
        Assert.Equal("no", (await Docker.RunAsync(["container", "inspect", "-f", "{{.HostConfig.RestartPolicy.Name}}", services.Postgres.Container],
            null, CancellationToken.None)).Trim());
    }

    // A host may stop a shared service nobody used for 30 minutes; the next run that needs it starts it.
    [Fact]
    public async Task Start_stopped_starts_a_stopped_container_in_place_and_waits_until_it_is_healthy()
    {
        var id = await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", services.Postgres.Container], null, CancellationToken.None);
        await Docker.RunAsync(["stop", services.Postgres.Container], null, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        using var lease = Lease();
        var (started, absent) = await ServicesCommand.StartStoppedAsync(Docker, lease, [services.Postgres], deadline.Token);
        var again = await ServicesCommand.StartStoppedAsync(Docker, lease, [services.Postgres], deadline.Token);
        // Wanted from here on: the lease's end stops it under none of the other tests of this class.
        await services.RunServices("up");

        Assert.Equal(services.Postgres.Container, Assert.Single(started));
        Assert.Empty(absent);
        Assert.Empty(again.Started);
        Assert.Equal("healthy", (await Docker.InspectAsync(services.Postgres.Container, deadline.Token))!.Value.Health);
        Assert.Equal(id, await Docker.RunAsync(["container", "inspect", "-f", "{{.Id}}", services.Postgres.Container], null, CancellationToken.None));
    }

    // Its health check goes on failing inside a long start period, as a Keycloak's does that never gets up.
    [Fact]
    public async Task A_wait_for_a_container_that_does_not_come_up_says_what_it_waited_for_when_stopped()
    {
        var container = $"{services.Prefix}never-up";
        var image = HostServiceImage.All.Single(i => i.Kind == HostServiceKind.Postgres && i.Major == "18").Image;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await Docker.RunAsync(["run", "-d", "--name", container, "--label", TmanRunLabel.For(Environment.GetEnvironmentVariable("TMAN_RUN_ID")),
                "--memory", "64m", "--memory-swap", "64m", "--health-cmd", "false", "--health-interval", "1s", "--health-start-period", "300s",
                "--entrypoint", "sh", image, "-c", "echo still building; exec sleep 600"], null, deadline.Token);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));

            var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Docker.WaitHealthyAsync(container, stop.Token).WaitAsync(deadline.Token));

            Assert.Contains($"{container} was not healthy", stopped.Message);
            Assert.Contains("running, starting", stopped.Message);
            Assert.Contains("still building", stopped.Message);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await Docker.RunAsync(["rm", "-f", "-v", container], null, cleanup.Token);
        }
    }

    [Fact]
    public async Task Start_stopped_makes_nothing_for_a_container_docker_does_not_have()
    {
        var gone = services.Postgres with { Container = $"wtt-absent-{Guid.NewGuid():N}" };

        using var lease = Lease();
        var (started, absent) = await ServicesCommand.StartStoppedAsync(Docker, lease, [gone], CancellationToken.None);

        Assert.Empty(started);
        Assert.Equal(gone.Container, Assert.Single(absent));
        Assert.Null(await Docker.InspectAsync(gone.Container, CancellationToken.None));
    }

    // The lease on a real container, whose start time is docker's: a run's service goes with its last user, and one started by hand stays.
    [Fact]
    public async Task The_last_of_two_leases_stops_the_container_a_run_started()
    {
        await Docker.RunAsync(["stop", services.Postgres.Container], null, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var first = Lease();
        await ServicesCommand.StartStoppedAsync(Docker, first, [services.Postgres], deadline.Token);
        var firstWatcher = LeaseWatchers.Of(services.Postgres.Container)[^1];
        using var second = Lease();
        await ServicesCommand.StartStoppedAsync(Docker, second, [services.Postgres], deadline.Token);
        var secondWatcher = LeaseWatchers.Of(services.Postgres.Container)[^1];

        first.Dispose();
        await LeaseWatchers.UntilGoneAsync(firstWatcher);
        var whileUsed = await Docker.InspectAsync(services.Postgres.Container, deadline.Token);
        second.Dispose();
        await LeaseWatchers.UntilGoneAsync(secondWatcher);
        var after = await Docker.InspectAsync(services.Postgres.Container, deadline.Token);
        // The other tests of this class find it running.
        await services.RunServices("up");

        Assert.Equal("running", whileUsed!.Value.State);
        Assert.Equal("exited", after!.Value.State);
    }

    [Theory]
    [InlineData("docker start")]
    [InlineData("services up")]
    public async Task A_container_started_by_hand_outlives_the_runs_that_use_it(string how)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await Docker.RunAsync(["stop", services.Postgres.Container], null, deadline.Token);
        using var lease = Lease();
        // `up` while a run has it: that run started the container, and somebody now wants it to stay.
        if (how == "services up") await ServicesCommand.StartStoppedAsync(Docker, lease, [services.Postgres], deadline.Token);
        if (how == "services up") await services.RunServices("up");
        else await Docker.RunAsync(["start", services.Postgres.Container], null, deadline.Token);
        await ServicesCommand.StartStoppedAsync(Docker, lease, [services.Postgres], deadline.Token);
        var watcher = LeaseWatchers.Of(services.Postgres.Container)[^1];

        lease.Dispose();
        await LeaseWatchers.UntilGoneAsync(watcher);

        Assert.Equal("running", (await Docker.InspectAsync(services.Postgres.Container, deadline.Token))!.Value.State);
    }

    private ServiceLease Lease() => new(Docker, ServiceLease.DirectoryUnder(services.Home), [services.Postgres.Container], TimeSpan.FromSeconds(1));

    // Before the builds, so a run on a host whose service was stopped as idle does not fail its tiers on a refused connection.
    [Fact]
    public async Task Worktrack_test_starts_a_stopped_service_its_tiers_need_before_the_builds()
    {
        await Docker.RunAsync(["stop", services.Postgres.Container], null, CancellationToken.None);
        using var ground = RunnerGround.Create(
            "build \"sh\" \"-c\" \"docker container inspect -f '{{.State.Health.Status}}' " + services.Postgres.Container + " > health-at-build.txt\"\n" +
            "postgres \"18\" {\n  migrate \"m\"\n  schema \"s\"\n  app-role \"app\"\n}\n" + RunnerGround.Tier("unit", "  needs \"postgres\"\n"));
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), [services.Postgres]);

        var output = await HostServicesFixture.Run(ground);

        Assert.Contains($"started {services.Postgres.Container}, which was stopped; it is healthy", output.Stderr);
        Assert.Equal("healthy", ground.Read("health-at-build.txt").Trim());
    }

    [Fact]
    public async Task Status_names_each_service_s_container_port_health_and_cpu_limit_only()
    {
        var status = await services.RunServices("status");

        Assert.True(status.Exit == 0, status.ToString());
        Assert.Matches(await HostServicesFixture.HealthyStatusLine(services.Postgres), status.Stdout.Trim());
        Assert.DoesNotContain(services.Postgres.AdminPassword, status.Stdout + status.Stderr);
    }

    [Fact]
    public async Task Status_on_a_host_with_no_services_is_missing_naming_up()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));

        var status = await ground.Run("services", "status");

        Assert.Equal(CheckExitCodes.Missing, status.Exit);
        Assert.Contains("run `testwalk services up`", status.Stderr);
    }

    // The Postgres images declare their data folder as a volume, so docker makes an unnamed one with each container. What
    // `up` makes again takes its own along; a volume with a name is somebody's, whatever container it is mounted in.
    [Fact]
    public async Task Up_removes_the_unnamed_volume_of_a_container_that_never_started_and_keeps_a_named_one()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var half = services.Postgres with { Container = $"{services.Prefix}half-pg18", Port = LoopbackPort.Pick() };
        var named = $"{services.Prefix}named";
        HostServicesFile.Write(HostServicesFile.PathUnder(ground.Home), [half]);
        var image = HostServiceImage.All.Single(i => i.Kind == HostServiceKind.Postgres && i.Major == "18").Image;
        try
        {
            await Docker.RunAsync(["create", "--name", half.Container, "--label", TmanRunLabel.For(Environment.GetEnvironmentVariable("TMAN_RUN_ID")),
                "--memory", "64m", "--memory-swap", "64m", "-v", $"{named}:/kept", image], null, deadline.Token);
            var unnamed = Assert.Single(await VolumesOf(half.Container, deadline.Token), v => v != named);
            Assert.Contains(unnamed, await Volumes(deadline.Token));
            var (stdout, stderr) = (new StringWriter(), new StringWriter());

            var exit = await ServicesCommand.RunAsync(["up"], services.Environment, services.UpDirectory, ground.Home, stdout, stderr, deadline.Token);

            Assert.True(exit == 0, $"{stdout}{stderr}");
            Assert.Contains($"{half.Container}: created", stdout.ToString());
            var left = await Volumes(deadline.Token);
            Assert.DoesNotContain(unnamed, left);
            Assert.Contains(named, left);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await Docker.RunAsync(["rm", "-f", "-v", half.Container], null, cleanup.Token);
            await Docker.RunAsync(["volume", "rm", "-f", named], null, cleanup.Token);
        }
    }

    private static async Task<string[]> VolumesOf(string container, CancellationToken ct) => Lines(await Docker.RunAsync(
        ["container", "inspect", "-f", "{{range .Mounts}}{{println .Name}}{{end}}", container], null, ct));

    private static async Task<string[]> Volumes(CancellationToken ct) => Lines(await Docker.RunAsync(["volume", "ls", "-q"], null, ct));

    private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // A container made outside the file holds an admin password nobody kept.
    [Fact]
    public async Task Up_refuses_a_container_the_file_does_not_name()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        // An empty HOME, the fixture's prefix: its pg18 exists, and this HOME's file names nothing.
        var exit = await ServicesCommand.RunAsync(["up"],
            name => name == ServicesCommand.PrefixVariable ? services.Prefix : Environment.GetEnvironmentVariable(name),
            services.UpDirectory, ground.Home, stdout, stderr, deadline.Token);

        Assert.Equal(CheckExitCodes.Unreadable, exit);
        Assert.Contains($"{services.Postgres.Container} exists but", stderr.ToString());
        Assert.False(File.Exists(HostServicesFile.PathUnder(ground.Home)), "up wrote a file for a container it did not make");
    }
}

/// <summary><c>services up</c> against another one in progress, which needs no docker: it is refused before docker is looked for.</summary>
[Trait("Tier", "Unit")]
public sealed class ServicesUpLockTests
{
    // Two at once would each pick a port and a password and write the file, and the container one
    // of them made would not have the password the file kept.
    [LinuxFact]
    public async Task Up_while_another_up_holds_the_services_file_is_refused()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var file = HostServicesFile.PathUnder(ground.Home);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var other = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        var exit = await ServicesCommand.RunAsync(["up"], name => name == "PATH" ? "" : null, ground.Root, ground.Home, stdout, stderr, CancellationToken.None);

        Assert.Equal(CheckExitCodes.Unreadable, exit);
        Assert.Contains("another `testwalk services up` is running on this host", stderr.ToString());
        Assert.False(File.Exists(file));
    }
}
