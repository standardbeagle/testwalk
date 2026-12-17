using Testwalk.Drivers.Builtin;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class DotnetDriverUnitTests
{
    [Theory]
    [InlineData("7ms", 0.007)]
    [InlineData("1s 234ms", 1.234)]
    [InlineData("2m 3s", 123)]
    [InlineData("12 ms", 0.012)]
    [InlineData("< 1 ms", 0.001)]
    public void Durations_read_as_dotnet_test_prints_them(string text, double seconds) =>
        Assert.Equal(seconds, DotnetDriver.Seconds(text)!.Value, 3);

    [Theory]
    [InlineData("  Passed Ns.T.Plain [3 ms]", "Ns.T.Plain", "3 ms")]
    [InlineData("  Failed Ns.T.Theory(sizes: [10\"···) [1 s]", "Ns.T.Theory(sizes: [10\"···)", "1 s")]
    [InlineData("  Passed Ns.T.Theory(x: [1, 2]) [< 1 ms]", "Ns.T.Theory(x: [1, 2])", "< 1 ms")]
    public void A_vstest_result_reads_its_duration_from_the_last_bracket(string line, string name, string time)
    {
        var read = DotnetDriver.VstestLine(line);
        Assert.Equal(name, read!.Value.Name);
        Assert.Equal(time, read.Value.Time);
    }

    [Fact]
    public void The_testing_platform_is_read_from_the_nearest_global_json()
    {
        var root = Directory.CreateTempSubdirectory("testwalk-globaljson-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "tests", "A"));
            File.WriteAllText(Path.Combine(root.FullName, "global.json"), """{ "test": { "runner": "Microsoft.Testing.Platform" } }""");
            Assert.True(DotnetDriver.UsesTestingPlatform(Path.Combine(root.FullName, "tests", "A", "A.csproj"), root.FullName));
            File.WriteAllText(Path.Combine(root.FullName, "global.json"), """{ "sdk": { "version": "10.0.100" } }""");
            Assert.False(DotnetDriver.UsesTestingPlatform(Path.Combine(root.FullName, "tests", "A", "A.csproj"), root.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}

/// <summary>The dotnet driver against samples/dotnet (xUnit v3 on Microsoft.Testing.Platform), through the built tool.</summary>
[Trait("Tier", "Integration")]
public sealed class DotnetDriverTests
{
    [Fact]
    public async Task The_sample_s_failure_is_told_with_its_repro_its_flake_labelled_and_its_skip_counted()
    {
        using var sample = new SampleGround("dotnet");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"dotnet\" \"Sample.Tests\"\n}\n");

        var run = await sample.RunAsync([], new()
        {
            ["SAMPLE_FAIL"] = "Subtracts",
            ["SAMPLE_FLAKY_FILE"] = Path.Combine(sample.Home, "flaky-ran"),
        });

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Equal("fail", run.Result.GetProperty("result").GetString());
        var failed = run.Of("fail").Select(e => e.GetProperty("test").GetString()).ToArray();
        Assert.Contains("Sample.Tests.ArithmeticTests.Subtracts", failed);
        var subtracts = run.Of("fail").First(e => e.GetProperty("test").GetString() == "Sample.Tests.ArithmeticTests.Subtracts");
        Assert.Contains("asked to fail", subtracts.GetProperty("message").GetString());
        Assert.StartsWith("dotnet test --project Sample.Tests", subtracts.GetProperty("repro").GetString());
        Assert.Equal("ArithmeticTests.cs", Path.GetFileName(subtracts.GetProperty("file").GetString()));
        Assert.Equal(["Sample.Tests.ArithmeticTests.Flaky"], run.Of("flake").Select(e => e.GetProperty("test").GetString()));
        Assert.Contains(run.Lines, l => l.Contains("driver dotnet") && l.Contains("4 tests listed"));
    }

    [Fact]
    public async Task A_second_run_runs_the_last_failure_first()
    {
        using var sample = new SampleGround("dotnet");
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"dotnet\" \"Sample.Tests\"\n  flake-retries 0\n}\n");
        await sample.RunAsync([], new() { ["SAMPLE_FAIL"] = "Subtracts" });

        var run = await sample.RunAsync([], new() { ["SAMPLE_FAIL"] = "Subtracts" });

        Assert.Contains(run.Lines, l => l.Contains("recentfailure 1"));
        var order = run.Lines.Where(l => l.StartsWith("FAIL ", StringComparison.Ordinal)).ToArray();
        Assert.Single(order);
    }
}
