namespace Sample.Tests;

// The sample the dotnet driver's end-to-end test runs: SAMPLE_FAIL names a test to fail, and
// SAMPLE_FLAKY_FILE makes Flaky fail the first time it runs (the file absent) and pass after.
public sealed class ArithmeticTests
{
    [Fact]
    public void Adds() => Assert.Equal(4, 2 + 2);

    [Fact]
    public void Subtracts()
    {
        if (Environment.GetEnvironmentVariable("SAMPLE_FAIL") == "Subtracts") Assert.Fail("asked to fail");
        Assert.Equal(0, 2 - 2);
    }

    [Fact]
    public void Flaky()
    {
        if (Environment.GetEnvironmentVariable("SAMPLE_FLAKY_FILE") is { Length: > 0 } file && !File.Exists(file))
        {
            File.WriteAllText(file, "ran");
            Assert.Fail("fails the first time");
        }
    }

    [Fact(Skip = "shows a skip")]
    public void Skipped() { }
}
