using System.Collections.Immutable;
using Testwalk.Drivers;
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
    public void A_vstest_result_without_a_duration_is_one_only_when_it_names_a_known_test()
    {
        Assert.Equal(("Skipped", "Ns.T.Later", ""), DotnetDriver.VstestLine("  Skipped Ns.T.Later", n => n == "Ns.T.Later"));
        Assert.Equal(("Skipped", "Ns.T.Later [linux]", ""), DotnetDriver.VstestLine("  Skipped Ns.T.Later [linux]", n => n == "Ns.T.Later [linux]"));
        Assert.Equal(("Passed", "Ns.T.Later", "3 ms"), DotnetDriver.VstestLine("  Passed Ns.T.Later [3 ms]", n => n == "Ns.T.Later"));
        Assert.Null(DotnetDriver.VstestLine("  Failed to connect [ECONNREFUSED]"));
        Assert.Null(DotnetDriver.VstestLine("  Failed to connect", n => n == "Ns.T.Later"));
    }

    [Fact]
    public void A_vstest_theory_case_is_known_by_its_method_and_keeps_its_duration()
    {
        Assert.Equal(("Passed", "Ns.T.Rows(row: Row { Text = [a] })", "3 ms"), DotnetDriver.VstestLine("  Passed Ns.T.Rows(row: Row { Text = [a] }) [3 ms]", n => n == "Ns.T.Rows"));
        Assert.Equal(("Passed", "Ns.T.Rows(row: Row { Text = two", ""), DotnetDriver.VstestLine("  Passed Ns.T.Rows(row: Row { Text = two", n => n == "Ns.T.Rows"));
        Assert.Null(DotnetDriver.VstestLine("  Failed to connect (refused)", n => n == "Ns.T.Rows"));
    }

    [Theory]
    [InlineData("  Error Message:", DotnetDriver.DetailLine.Keep)]
    [InlineData("Expected: \"abc\"", DotnetDriver.DetailLine.Keep)]
    [InlineData("", DotnetDriver.DetailLine.Keep)]
    [InlineData("--- End of stack trace from previous location ---", DotnetDriver.DetailLine.Keep)]
    [InlineData("[xUnit.net 00:00:00.31]     Ns.T.Other [FAIL]", DotnetDriver.DetailLine.Skip)]
    [InlineData("  Standard Output Messages:", DotnetDriver.DetailLine.End)]
    [InlineData("  Debug Traces Messages:", DotnetDriver.DetailLine.End)]
    [InlineData("Test Run Failed.", DotnetDriver.DetailLine.End)]
    [InlineData("Total tests: 2", DotnetDriver.DetailLine.End)]
    public void A_vstest_failure_runs_to_its_captured_output_or_the_summary(string line, DotnetDriver.DetailLine read) =>
        Assert.Equal(read, DotnetDriver.VstestDetail(line));

    [Fact]
    public void A_long_batch_is_filtered_by_its_classes()
    {
        ImmutableArray<string> ids = [.. Enumerable.Range(0, 401).Select(i => $"Ns.{(i % 2 == 0 ? "A" : "Outer+B")}.Holds{i}(x: \"a.b\")")];

        Assert.Equal(["--filter", "FullyQualifiedName~Ns.A.|FullyQualifiedName~Ns.Outer+B."], DotnetDriver.BatchFilter(ids, platform: false).ToArray());
        Assert.Equal(["--filter-class", "Ns.A", "--filter-class", "Ns.Outer+B"], DotnetDriver.BatchFilter(ids, platform: true).ToArray());
        Assert.Equal(["--filter", "FullyQualifiedName=Ns.A.Holds0"], DotnetDriver.BatchFilter(ids[..1], platform: false).ToArray());
        // A name of its own says no class, and a filter would leave the test out.
        Assert.Empty(DotnetDriver.BatchFilter(ids.Add("Adds two numbers. Then three"), platform: false));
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

    // VSTest prints all but the first line of a message at column 0 (standardbeagle/testwalk#3).
    [Fact]
    public async Task A_vstest_failure_keeps_its_expected_and_actual_lines()
    {
        using var sample = new SampleGround("dotnet");
        WriteVstestProject(sample);
        sample.Write("Old.Tests/TextTests.cs", """
            namespace Old.Tests;

            public class TextTests(Xunit.Abstractions.ITestOutputHelper output)
            {
                [Xunit.Fact]
                public void Differs()
                {
                    output.WriteLine("captured text");
                    Xunit.Assert.Fail("Expected: one\n  Passed Old.Tests.TextTests.Differs\nActual: two");
                }

                [Xunit.Fact]
                public void Holds() { }
            }
            """);
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"dotnet\" \"Old.Tests\"\n  flake-retries 0\n}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var failure = Assert.Single(run.Of("fail"));
        Assert.Equal("Old.Tests.TextTests.Differs", failure.GetProperty("test").GetString());
        var output = failure.GetProperty("output").GetString()!;
        Assert.Contains("Expected:", output);
        Assert.Contains("Actual:", output);
        Assert.Contains("Stack Trace:", output);
        Assert.DoesNotContain("Total tests", output);
        Assert.DoesNotContain("captured text", output);
    }

    // Such a theory is listed by its method's name and printed case by case, with its arguments.
    [Theory]
    [InlineData("Sample.Tests")]
    [InlineData("Old.Tests")]
    public async Task A_theory_whose_cases_are_known_only_when_it_runs_is_one_test(string project)
    {
        using var sample = new SampleGround("dotnet");
        if (project == "Old.Tests") WriteVstestProject(sample);
        sample.Write($"{project}/RecordTests.cs", """
            namespace Records;

            public record Row(string Text, int Number);

            public class RecordTests
            {
                public static Xunit.TheoryData<Row> Rows => new() { new Row("a [b] (c)", 1), new Row("two\nlines", 2), new Row("last", 3) };

                [Xunit.Theory]
                [Xunit.MemberData(nameof(Rows), DisableDiscoveryEnumeration = true)]
                public void Holds(Row row) => Xunit.Assert.True(row.Number > 0);

                [Xunit.Theory]
                [Xunit.MemberData(nameof(Rows), DisableDiscoveryEnumeration = true)]
                public void Breaks_once(Row row) => Xunit.Assert.True(row.Number != 2, "the second row broke\nExit code: 1\nTotal tests: Unknown\nTest Run Aborted.");
            }
            """);
        sample.Write("testwalk.kdl", $"tier \"unit\" {{\n  driver \"dotnet\" \"{project}\"\n  flake-retries 0\n}}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var failure = Assert.Single(run.Of("fail"));
        Assert.Equal("Records.RecordTests.Breaks_once", failure.GetProperty("test").GetString());
        Assert.Contains("the second row broke", failure.GetProperty("message").GetString());
    }

    // The name of a generic theory's case has its type arguments, "Holds<Int32>(value: 1)", which the method's own name and the filter have not.
    [Theory]
    [InlineData("Sample.Tests")]
    [InlineData("Old.Tests")]
    public async Task A_generic_theory_is_run_and_told_by_its_method_s_name(string project)
    {
        using var sample = new SampleGround("dotnet");
        if (project == "Old.Tests") WriteVstestProject(sample);
        sample.Write($"{project}/GenericTests.cs", """
            namespace Generics;

            public class GenericTests
            {
                public static System.Collections.Generic.IEnumerable<object[]> Values() => [[1], ["a"], [new System.Collections.Generic.List<int> { 1 }]];

                [Xunit.Theory]
                [Xunit.MemberData(nameof(Values), DisableDiscoveryEnumeration = true)]
                public void Holds_when_run<T>(T value) => Xunit.Assert.NotEqual("", value!.ToString());

                [Xunit.Theory]
                [Xunit.InlineData(1)]
                [Xunit.InlineData("a")]
                public void Holds_when_listed<T>(T value) => Xunit.Assert.NotEqual("", value!.ToString());

                [Xunit.Theory]
                [Xunit.MemberData(nameof(Values), DisableDiscoveryEnumeration = true)]
                public void Breaks_on_text<T>(T value) => Xunit.Assert.False(value is string, "text broke");
            }
            """);
        sample.Write("testwalk.kdl", $"tier \"unit\" {{\n  driver \"dotnet\" \"{project}\"\n  flake-retries 0\n}}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var failure = Assert.Single(run.Of("fail"));
        Assert.Equal("Generics.GenericTests.Breaks_on_text", failure.GetProperty("test").GetString());
        Assert.Contains("text broke", failure.GetProperty("message").GetString());
    }

    // One project with failed tests (2) and one the filter leaves empty (8) make dotnet test exit 1, as a crash can.
    [Fact]
    public async Task A_test_s_own_text_is_not_read_as_an_assembly_s_exit_code()
    {
        using var sample = new SampleGround("dotnet");
        Directory.CreateDirectory(Path.Combine(sample.Repo, "Other.Tests"));
        foreach (var file in new[] { "Sample.Tests.csproj", "ArithmeticTests.cs" })
            File.Copy(Path.Combine(sample.Repo, "Sample.Tests", file), Path.Combine(sample.Repo, "Other.Tests", file.Replace("Sample", "Other")));
        sample.Write("All.slnx", """<Solution><Project Path="Sample.Tests/Sample.Tests.csproj" /><Project Path="Other.Tests/Other.Tests.csproj" /></Solution>""");
        sample.Write("Sample.Tests/TextTests.cs", """
            namespace Texts;

            public record Row(string Text);

            public class TextTests
            {
                public static Xunit.TheoryData<Row> Rows => new() { new Row("one\nExit code: 1\nend") };

                [Xunit.Theory]
                [Xunit.MemberData(nameof(Rows), DisableDiscoveryEnumeration = true)]
                public void Holds(Row row) => Xunit.Assert.NotNull(row);

                [Xunit.Fact]
                public void Breaks() => Xunit.Assert.Fail("broke\nExit code: 1\nend");
            }
            """);
        var driver = new DotnetDriver();
        await driver.StartAsync(sample.Repo, ["All.slnx"], CancellationToken.None);
        await driver.ListAsync(CancellationToken.None);
        var events = new List<DriverEvent>();

        var (exit, _) = await driver.RunAsync(["Texts.TextTests.Holds", "Texts.TextTests.Breaks"], sample.Home,
            e => { events.Add(e); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(1, exit);
        Assert.Equal([("Texts.TextTests.Breaks", DriverOutcome.Fail), ("Texts.TextTests.Holds", DriverOutcome.Pass)], events.Select(e => (e.Test, e.Outcome)).Order());
    }

    [Theory]
    [InlineData("Sample.Tests")]
    [InlineData("Old.Tests")]
    public async Task A_theory_cut_short_by_a_crash_has_not_passed(string project)
    {
        using var sample = new SampleGround("dotnet");
        if (project == "Old.Tests") WriteVstestProject(sample);
        sample.Write($"{project}/CrashTests.cs", """
            namespace Crash;

            public class CrashTests
            {
                public static Xunit.TheoryData<int> Rows => new() { 1, 2 };

                [Xunit.Theory]
                [Xunit.MemberData(nameof(Rows), DisableDiscoveryEnumeration = true)]
                public void Dies_on_the_second(int row)
                {
                    if (row == 1) return;
                    System.Threading.Thread.Sleep(3000); // until the first row's result is printed: VSTest sends them in batches
                    System.Environment.Exit(3); // without a stack trace, which would push that result out of the tail
                }
            }
            """);
        sample.Write("testwalk.kdl", $"tier \"unit\" {{\n  driver \"dotnet\" \"{project}\"\n  flake-retries 0\n}}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var failure = run.Of("fail").First(e => e.GetProperty("test").GetString() == "Crash.CrashTests.Dies_on_the_second");
        Assert.Contains("assed Crash.CrashTests.Dies_on_the_second(row: 1)", failure.GetProperty("output").GetString());
    }

    [Fact]
    public async Task A_theory_cut_short_by_vstest_s_session_timeout_has_not_passed()
    {
        using var sample = new SampleGround("dotnet");
        WriteVstestProject(sample);
        sample.Write("Old.Tests/Directory.Build.props", "<Project><PropertyGroup><RunSettingsFilePath>$(MSBuildThisFileDirectory)short.runsettings</RunSettingsFilePath></PropertyGroup></Project>");
        // The limit also covers the start of the test host, so it leaves a slow machine time to get to the first row's result.
        sample.Write("Old.Tests/short.runsettings", "<RunSettings><RunConfiguration><TestSessionTimeout>30000</TestSessionTimeout></RunConfiguration></RunSettings>");
        sample.Write("Old.Tests/SlowTests.cs", """
            namespace Slow;

            public class SlowTests
            {
                public static Xunit.TheoryData<int> Rows => new() { 1, 2 };

                [Xunit.Theory]
                [Xunit.MemberData(nameof(Rows), DisableDiscoveryEnumeration = true)]
                public void Hangs_on_the_second(int row)
                {
                    if (row == 1) System.Threading.Thread.Sleep(6_000); // stands in for a test host that is slow to start
                    else System.Threading.Thread.Sleep(300_000); // far past the limit: a session that is not stopped passes, and this test fails
                }
            }
            """);
        sample.Write("testwalk.kdl", "tier \"unit\" {\n  driver \"dotnet\" \"Old.Tests\"\n  flake-retries 0\n}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        var failure = Assert.Single(run.Of("fail"));
        Assert.Equal("Slow.SlowTests.Hangs_on_the_second", failure.GetProperty("test").GetString());
        Assert.Contains("Passed Slow.SlowTests.Hangs_on_the_second(row: 1)", failure.GetProperty("output").GetString());
    }

    private static void WriteVstestProject(SampleGround sample)
    {
        Directory.CreateDirectory(Path.Combine(sample.Repo, "Old.Tests"));
        sample.Write("global.json", "{}");
        sample.Write("Old.Tests/Old.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
            </Project>
            """);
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
