using Testwalk.Engine;

namespace Testwalk.Tests;

public sealed class CommandLineTests
{
    [Theory]
    [InlineData("sh -c sleep 86400", "sh", "-c", "sleep 86400")]
    [InlineData("tool --password=*** --port 80", "tool", "--password=hunter2", "--port", "80")]
    [InlineData("tool --api-key *** run", "tool", "--api-key", "hunter2", "run")]
    [InlineData("sh -c GITHUB_TOKEN=*** ./go", "sh", "-c", "GITHUB_TOKEN=hunter2 ./go")]
    [InlineData("curl -H Authorization: Bearer *** x", "curl", "-H", "Authorization: Bearer hunter2", "x")]
    [InlineData("psql postgres://app:***@db/x", "psql", "postgres://app:hunter2@db/x")]
    [InlineData("app Host=db;Password=***;Port=1", "app", "Host=db;Password=hunter2;Port=1")]
    [InlineData("app --secret=***", "app", "--secret='hunter2 hunter2'")]
    [InlineData("sh -c a b", "sh", "-c", "a\n  b")]
    public void A_command_line_is_shown_without_its_secrets(string shown, params string[] arguments) =>
        Assert.Equal(shown, CommandLine.Shown(arguments));

    [Fact]
    public void A_long_command_line_is_cut() =>
        Assert.Equal(CommandLine.MaxLength + 3, CommandLine.Shown([new string('x', 5000)]).Length);
}
