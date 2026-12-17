using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>A repository outside worktrack names its file testwalk.kdl; worktrack's name is read when that one is absent.</summary>
[Trait("Tier", "Integration")]
public sealed class PlanFileNameTests
{
    [Fact]
    public async Task A_testwalk_kdl_is_read_in_preference_to_worktrack_test_kdl()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("old"));
        ground.Write(ModuleMap.TestwalkFileName, RunnerGround.Tier("new"));
        ground.Cases("new", "a passed 0.01");
        ground.Cases("old", "b passed 0.01");

        var output = await ground.Run();

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("new  1 tests", output.Stderr);
        Assert.DoesNotContain("old  ", output.Stderr);
    }

    [Fact]
    public void Without_testwalk_kdl_the_worktrack_name_is_the_plan()
    {
        var repo = Directory.CreateTempSubdirectory("testwalk-name-");
        try
        {
            Assert.Equal(Path.Combine(repo.FullName, TestPlan.FileName), ModuleMap.PathIn(repo.FullName));
            File.WriteAllText(Path.Combine(repo.FullName, ModuleMap.TestwalkFileName), "");
            Assert.Equal(Path.Combine(repo.FullName, ModuleMap.TestwalkFileName), ModuleMap.PathIn(repo.FullName));
        }
        finally
        {
            repo.Delete(recursive: true);
        }
    }
}
