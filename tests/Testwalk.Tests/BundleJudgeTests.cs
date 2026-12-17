using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary><c>bundle</c> end to end: the tier's command writes the build output, and <c>worktrack test</c> measures it.</summary>
[Trait("Tier", "Integration")]
public sealed class BundleJudgeTests
{
    [Fact]
    public async Task A_bundle_over_its_limit_fails_the_tier_and_one_never_built_is_unreadable()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("web", "  bundle \"dist\" \"2kB\"\n"));
        ground.Cases("web", "renders passed 0.01");
        ground.Write("then-web.sh", "mkdir -p dist/assets && head -c 3000 /dev/urandom > dist/assets/app.js\n");

        var output = await ground.Run();

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Matches("^the 1 \\.js and \\.css files under dist gzip to 3\\.0 kB, over its bundle of 2\\.0 kB, largest first: assets/app\\.js 3\\.0 kB$", Assert.Single(output.Messages()));

        ground.Write("then-web.sh", "rm -rf dist\n");
        output = await ground.Run();

        Assert.Equal(CheckExitCodes.Unreadable, output.Exit);
        Assert.StartsWith("tier 'web': bundle 'dist' is not a directory in the repository", output.Json.GetProperty("reason").GetString());
    }
}
