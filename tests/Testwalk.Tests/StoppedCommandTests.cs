namespace Testwalk.Tests;

/// <summary>
/// A command stopped by a signal says so and exits; it does not crash. A CI runner kept a core dump of
/// <c>testwalk services up</c>, stopped while it waited for a service, whose cancelled call left Main unhandled.
/// </summary>
public sealed class StoppedCommandTests
{
    [LinuxFact]
    public async Task Services_up_stopped_while_it_waits_exits_143_and_says_so()
    {
        if (OperatingSystem.IsWindows()) return;     // a shell script stands in for docker
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ground = Directory.CreateTempSubdirectory("testwalk-stopped-").FullName;
        try
        {
            // A docker that says it was asked and then never answers.
            var asked = Path.Combine(ground, "asked");
            var bin = Directory.CreateDirectory(Path.Combine(ground, "bin")).FullName;
            var docker = Path.Combine(bin, "docker");
            await File.WriteAllTextAsync(docker, $"#!/bin/sh\n: > '{asked}'\nexec sleep 120\n", limit.Token);
            File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            await using var command = WorktrackProcess.Start("services up", ["services", "up"], new Dictionary<string, string>
            {
                ["HOME"] = ground,
                ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH"),
            }, ground);
            while (!File.Exists(asked)) await Task.Delay(50, limit.Token);

            var exit = await command.Stop(limit.Token);

            Assert.True(exit == 143, $"exit {exit}: {string.Join('\n', command.Lines)}");
            Assert.Contains(command.Lines, l => l.Contains("stopped (SIGINT or SIGTERM)", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(ground, recursive: true);
        }
    }
}
