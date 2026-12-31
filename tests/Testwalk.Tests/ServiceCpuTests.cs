using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>A shared service's CPU limit, the owner's setting for it, and what its cgroup's counts say of a run.</summary>
[Trait("Tier", "Unit")]
public sealed class ServiceCpuTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(8, 2)]
    [InlineData(12, 3)]
    [InlineData(32, 8)]
    public void The_limit_is_a_quarter_of_the_machine_and_at_least_two(int cores, int limit) => Assert.Equal(limit, ServiceCpu.LimitFor(cores));

    [Theory]
    [InlineData(2, 8, false, true)]
    [InlineData(8, 8, false, false)]
    [InlineData(16, 8, false, false)]
    [InlineData(0, 8, false, false)]
    [InlineData(16, 8, true, true)]
    [InlineData(2, 8, true, true)]
    [InlineData(0, 8, true, true)]
    [InlineData(8, 8, true, false)]
    public void The_machine_s_share_only_raises_a_limit_and_a_named_one_holds_both_ways(int current, int limit, bool named, bool changes) =>
        Assert.Equal(changes, ServiceCpu.Changes(current, limit, named));

    [LinuxFact]
    public void The_services_file_keeps_the_cpus_its_owner_wrote()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var file = HostServicesFile.PathUnder(ground.Home);
        var plain = new HostService(HostServiceKind.Postgres, "18", "pg", 5000, "postgres", "never-used");
        HostService[] services = [plain with { Cpus = 5 }, plain with { Major = "17" }];

        HostServicesFile.Write(file, services);

        Assert.Equal(services, HostServicesFile.Read(file));
        Assert.Single(File.ReadAllLines(file), l => l.Contains("cpus", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("\"4\"")]
    public void A_cpus_that_is_no_whole_number_of_at_least_one_is_refused(string cpus)
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var file = Path.Combine(ground.Home, "services.kdl");
        File.WriteAllText(file, $"postgres \"18\" {{\n  container \"pg\"\n  port 5000\n  admin-user \"postgres\"\n  admin-password \"never-used\"\n  cpus {cpus}\n}}\n");

        var refused = Assert.Throws<HostServicesFileException>(() => HostServicesFile.Read(file));

        Assert.Contains("needs a whole number of at least 1 as cpus", refused.Message);
        Assert.DoesNotContain("never-used", refused.Message);
    }

    [Fact]
    public void The_share_throttled_is_of_the_slices_since_the_start()
    {
        var start = CpuSlices.Parse("usage_usec 5\nnr_periods 100\nnr_throttled 90\nthrottled_usec 7\n")!.Value;

        Assert.Equal(new CpuSlices(100, 90), start);
        Assert.Equal(0.9, start.ShareSince(default));
        Assert.Equal(0.25, new CpuSlices(300, 140).ShareSince(start));
        Assert.Null(start.ShareSince(start));
        // Started anew meanwhile: its counts began at zero.
        Assert.Null(new CpuSlices(120, 3).ShareSince(start));
        Assert.Null(CpuSlices.Parse("usage_usec 5\nuser_usec 3\n"));
    }
}
