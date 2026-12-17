using Testwalk.Engine;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class TierEnvAndBuildPlanTests
{
    [Fact]
    public void A_tier_reads_its_own_env_builds_and_a_gen_node()
    {
        var plan = TestPlanFile.Read("""
            tier "models" {
              env "TMAN_BIN" "build/tman"
              build "make" "driver"
              statewalk "gen" "lamp.kdl" "--out" "features"
              statewalk "check" "lamp.kdl"
            }
            """);
        var tier = plan.Tiers.Single();
        Assert.Equal("build/tman", tier.Env.Single(e => e.Key == "TMAN_BIN").Value);
        Assert.Equal(["make", "driver"], tier.Builds.Single().Argv.ToArray());
        Assert.Equal(["gen", "check"], tier.Models.Select(m => m.Command));
        Assert.Empty(plan.Builds);
    }

    [Theory]
    [InlineData("env \"lower\" \"x\"", "not an environment variable name")]
    [InlineData("env \"A\" \"x\"\n  env \"A\" \"y\"", "set twice")]
    [InlineData("statewalk \"gen\" \"lamp.kdl\"", "--out")]
    public void A_tier_refuses_a_bad_env_or_gen(string body, string why)
    {
        var refused = Assert.Throws<TestPlanRefusedException>(() => TestPlanFile.Read($"tier \"models\" {{\n  {body}\n  statewalk \"check\" \"m.kdl\"\n}}\n"));
        Assert.Contains(why, refused.Message);
    }
}

/// <summary>What tman's adoption of testwalk found missing, through the built tool on samples/models.</summary>
[Trait("Tier", "Integration")]
public sealed class AdoptionGapsRunTests
{
    [Fact]
    public async Task A_tiers_env_and_builds_reach_only_that_tier_and_the_result_line_counts_its_tests()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", """
            tier "models" {
              env "LAMP_GREETING" "hi"
              build "sh" "-c" "test \"$LAMP_GREETING\" = hi && touch models-built"
              statewalk "gen" "lamp.kdl" "--out" "generated"
              statewalk "check" "lamp.kdl"
              statewalk "run" "lamp.kdl" "generated" "--driver" "python3 driver.py"
            }
            tier "other" {
              build "sh" "-c" "touch other-built"
              run "sh" "-c" "test -z \"$LAMP_GREETING\""
              reports "none"
            }
            """);

        var run = await sample.RunAsync(["--tier", "models"]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.True(File.Exists(Path.Combine(sample.Repo, "models-built")));
        Assert.False(File.Exists(Path.Combine(sample.Repo, "other-built")), "another tier's build ran");
        var tests = run.Result.GetProperty("tests");
        Assert.Equal(8, tests.GetProperty("passed").GetInt32()); // gen, check and six scenarios
        Assert.Equal(0, tests.GetProperty("failed").GetInt32());
        Assert.Equal(8, tests.GetProperty("tiers").GetProperty("models").GetProperty("passed").GetInt32());

        var other = await sample.RunAsync(["--tier", "other"]);
        Assert.True(other.Exit == 0, other.ToString());
    }

    [Fact]
    public async Task A_failed_tier_build_fails_that_tier_naming_it()
    {
        using var sample = new SampleGround("models");
        sample.Write("testwalk.kdl", "tier \"models\" {\n  build \"sh\" \"-c\" \"exit 3\"\n  statewalk \"check\" \"lamp.kdl\"\n}\n");

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains("its build 'sh -c exit 3' (line 2) failed, exit 3", run.Lines.Last());
    }
}
