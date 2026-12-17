using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Testwalk.Reports;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary><c>worktrack test init</c> and the run's staleness check, end to end through the CLI.</summary>
[Trait("Tier", "Integration")]
public sealed class TestAdaptersTests
{
    private const string DotnetDirectory = "tests/Worktrack.Testing";
    private static readonly string[] DotnetFiles = ["AppClient.cs", "ClientCookies.cs", "Oidc.cs", "RouteTimer.cs", "TestServices.cs", "Worktrack.Testing.csproj"];

    private static RunnerGround Ground()
    {
        var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        ground.Cases("unit", "a passed 0.01");
        return ground;
    }

    private static string FirstLine(RunnerGround ground, string relative) => ground.Read(relative).Split('\n')[0];

    [Fact]
    public async Task Init_writes_the_adapter_at_this_runner_s_version_and_a_run_accepts_it()
    {
        using var ground = Ground();

        var init = await ground.Run("init", "dotnet");

        Assert.True(init.Exit == 0, init.ToString());
        foreach (var file in DotnetFiles)
        {
            var text = ground.Read($"{DotnetDirectory}/{file}");
            Assert.Contains($"Worktrack.Testing {TestAdapters.Version} sha256:", text.Split('\n')[0]);
            Assert.DoesNotContain("{{", text.Split('\n')[0]);
            Assert.Contains($"wrote {DotnetDirectory}/{file}", init.Stderr);
        }
        Assert.Contains("<PackageReference Include=\"xunit.v3.extensibility.core\" Version=\"1.0.0\" />", ground.Read($"{DotnetDirectory}/Worktrack.Testing.csproj"));
        Assert.Equal(0, (await ground.Run()).Exit);
    }

    // The adapters are not compiled here; the header's name is the one thing they share with the
    // reader, and DESIGN.md's query-cost section names the run that exercised their copying.
    [Fact]
    public async Task Both_adapters_copy_the_header_the_runner_names_into_their_records()
    {
        using var ground = Ground();
        Assert.Equal(0, (await ground.Run("init", "dotnet")).Exit);
        Assert.Equal(0, (await ground.Run("init", "ts")).Exit);

        Assert.Contains($"\"{RouteRecords.QueryCountsHeader}\"", ground.Read($"{DotnetDirectory}/RouteTimer.cs"));
        Assert.Contains($"'{RouteRecords.QueryCountsHeader}'", ground.Read("tests/worktrack-testing/index.ts"));
    }

    // A redeploy changes the version's +sha and nothing else, so it must stale nothing.
    [Fact]
    public async Task A_copy_from_another_build_of_the_same_adapter_is_this_runner_s()
    {
        using var ground = Ground();
        Assert.Equal(0, (await ground.Run("init", "ts")).Exit);
        const string index = "tests/worktrack-testing/index.ts";
        ground.Write(index, ground.Read(index).Replace(TestAdapters.Version, "0.9.0+old", StringComparison.Ordinal));

        var run = await ground.Run();

        Assert.True(run.Exit == 0, run.ToString());
    }

    // The copy is what init wrote from older content: its header hashes its own rest, which is not this runner's.
    [Fact]
    public async Task A_copy_of_other_content_is_refused_as_usage_naming_init_which_refreshes_it()
    {
        using var ground = Ground();
        Assert.Equal(0, (await ground.Run("init", "ts")).Exit);
        const string index = "tests/worktrack-testing/index.ts";
        var written = ground.Read(index);
        var split = written.IndexOf('\n', StringComparison.Ordinal) + 1;
        var rest = written[split..] + "// an older adapter's line\n";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rest)));
        var header = Regex.Replace(written[..split].Replace(TestAdapters.Version, "0.9.0+old", StringComparison.Ordinal), "sha256:[0-9a-f]{64}", $"sha256:{hash}");
        ground.Write(index, header + rest);

        var run = await ground.Run();

        Assert.Equal(CheckExitCodes.Usage, run.Exit);
        Assert.Contains($"the adapter in tests/worktrack-testing is not this runner's ({TestAdapters.Version}): {index} (from 0.9.0+old); run `testwalk init ts` to refresh it", run.Stderr);
        Assert.False(ground.Exists("argv-unit.txt"), "a tier ran beside a stale adapter");

        var refresh = await ground.Run("init", "ts");
        Assert.Contains($"refreshed {index}", refresh.Stderr);
        Assert.Contains(TestAdapters.Version, FirstLine(ground, index));
        Assert.Equal(0, (await ground.Run()).Exit);
    }

    // An edit is refused before anything is written: the deleted file stays deleted.
    [Fact]
    public async Task An_edited_copy_is_never_overwritten_and_init_writes_nothing()
    {
        using var ground = Ground();
        Assert.Equal(0, (await ground.Run("init", "dotnet")).Exit);
        var edited = ground.Read($"{DotnetDirectory}/Oidc.cs") + "// my change\n";
        ground.Write($"{DotnetDirectory}/Oidc.cs", edited);
        File.Delete(Path.Combine(ground.Repo, DotnetDirectory, "AppClient.cs"));

        var init = await ground.Run("init", "dotnet");

        Assert.Equal(CheckExitCodes.Usage, init.Exit);
        Assert.Contains($"{DotnetDirectory}/Oidc.cs was edited since init wrote it", init.Stderr);
        Assert.Equal(edited, ground.Read($"{DotnetDirectory}/Oidc.cs"));
        Assert.False(ground.Exists($"{DotnetDirectory}/AppClient.cs"));
    }

    private const string CentralProps = """
        <Project>
          <PropertyGroup>
            <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
          </PropertyGroup>
          <ItemGroup>
            <PackageVersion Include="xunit.v3" Version="3.1.0" />
            <PackageVersion Include="Npgsql" Version="9.0.3" />
          </ItemGroup>
        </Project>
        """;

    // Under central management a PackageReference's Version is NU1008 and a missing PackageVersion is NU1010.
    [Fact]
    public async Task Under_central_package_management_the_version_moves_to_the_props_at_xunit_s_version()
    {
        using var ground = Ground();
        ground.Write("Directory.Packages.props", CentralProps);

        var init = await ground.Run("init", "dotnet");

        Assert.True(init.Exit == 0, init.ToString());
        Assert.Contains("<PackageReference Include=\"xunit.v3.extensibility.core\" />", ground.Read($"{DotnetDirectory}/Worktrack.Testing.csproj"));
        Assert.Contains("    <PackageVersion Include=\"xunit.v3\" Version=\"3.1.0\" />\n    <PackageVersion Include=\"xunit.v3.extensibility.core\" Version=\"3.1.0\" />\n    <PackageVersion Include=\"Npgsql\"",
            ground.Read("Directory.Packages.props"));
        Assert.Contains("added xunit.v3.extensibility.core to Directory.Packages.props", init.Stderr);
        var run = await ground.Run();
        Assert.True(run.Exit == 0, run.ToString());

        var again = await ground.Run("init", "dotnet");
        Assert.Equal(0, again.Exit);
        Assert.DoesNotContain("added", again.Stderr);
        Assert.Single(ground.Read("Directory.Packages.props").Split('\n'), l => l.Contains("xunit.v3.extensibility.core", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Central_management_with_no_xunit_version_to_follow_is_refused_and_nothing_is_written()
    {
        using var ground = Ground();
        ground.Write("Directory.Packages.props", CentralProps.Replace("<PackageVersion Include=\"xunit.v3\" Version=\"3.1.0\" />", "", StringComparison.Ordinal));

        var init = await ground.Run("init", "dotnet");

        Assert.Equal(CheckExitCodes.Usage, init.Exit);
        Assert.Contains("declares no PackageVersion for xunit.v3, so init cannot tell which xunit.v3.extensibility.core to pin", init.Stderr);
        Assert.False(Directory.Exists(Path.Combine(ground.Repo, DotnetDirectory)));
    }

    [Theory]
    [InlineData(new[] { "init" }, "init takes one platform: dotnet or ts")]
    [InlineData(new[] { "init", "go" }, "init takes dotnet or ts, not 'go'")]
    public async Task Init_without_a_known_platform_is_usage(string[] args, string message)
    {
        using var ground = Ground();

        var init = await ground.Run(args);

        Assert.Equal(CheckExitCodes.Usage, init.Exit);
        Assert.Contains(message, init.Stderr);
    }
}
