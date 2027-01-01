using System.Diagnostics;
using System.Globalization;
using Testwalk.Reports;
using Testwalk.Git;
using Testwalk.Runs;

namespace Testwalk.Engine;

/// <summary>Docker refused or failed a command the host services needed; the message quotes it.</summary>
public sealed class DockerException(string message) : Exception(message);

/// <summary>
/// The docker CLI as the host services drive it: every call a process started through
/// <see cref="ProgramPath"/>, output bounded. A secret reaches docker on standard input (an
/// <c>--env-file /dev/stdin</c>), never in its argv, which any process on the host can read.
/// </summary>
public sealed class DockerCli(string docker)
{
    /// <summary>The docker this runs.</summary>
    public string Program => docker;

    /// <summary>The docker CLI on <paramref name="path"/>, or null when this host has none.</summary>
    public static DockerCli? Find(string? path) =>
        ProgramPath.Resolve("docker", Directory.GetCurrentDirectory(), path) is { } docker ? new DockerCli(docker) : null;

    /// <summary>Runs <c>docker <paramref name="args"/></c>, writing <paramref name="input"/> to its standard input; throws quoting its output unless it exits 0.</summary>
    public async Task<string> RunAsync(IReadOnlyList<string> args, string? input, CancellationToken ct)
    {
        var output = await RunUncheckedAsync(args, input, ct);
        return output.ExitCode == 0
            ? output.Stdout
            : throw new DockerException($"docker {string.Join(' ', args.Take(2))} failed, {output.Cited("docker")}");
    }

    /// <summary>
    /// The container's state (<c>running</c>, <c>exited</c>, ...) and health (<c>healthy</c>,
    /// <c>starting</c>, <c>unhealthy</c>, or empty with no health check), or null when there is no
    /// such container.
    /// </summary>
    public async Task<(string State, string Health, string StartedAt)?> InspectAsync(string container, CancellationToken ct)
    {
        var output = await RunUncheckedAsync(
            ["container", "inspect", "-f", "{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}|{{.State.StartedAt}}", container], null, ct);
        if (output.ExitCode != 0)
        {
            if (output.Stderr.Contains("No such container", StringComparison.OrdinalIgnoreCase)) return null;
            throw new DockerException($"docker container inspect {container} failed, {output.Cited("docker")}");
        }
        var parts = output.Stdout.Trim().Split('|');
        return (parts[0], parts[1], parts[2]);
    }

    /// <summary>The cores the docker daemon's machine has.</summary>
    public async Task<int> CoresAsync(CancellationToken ct) =>
        int.Parse((await RunAsync(["info", "-f", "{{.NCPU}}"], null, ct)).Trim(), CultureInfo.InvariantCulture);

    /// <summary>How many CPUs <paramref name="container"/> may use; 0 when it has no limit.</summary>
    public async Task<decimal> CpuLimitAsync(string container, CancellationToken ct) =>
        decimal.Parse((await RunAsync(["container", "inspect", "-f", "{{.HostConfig.NanoCpus}}", container], null, ct)).Trim(), CultureInfo.InvariantCulture)
            / 1_000_000_000;

    /// <summary>How many bytes of memory <paramref name="container"/> may use; 0 when it has no limit.</summary>
    public async Task<long> MemoryLimitAsync(string container, CancellationToken ct) =>
        long.Parse((await RunAsync(["container", "inspect", "-f", "{{.HostConfig.Memory}}", container], null, ct)).Trim(), CultureInfo.InvariantCulture);

    /// <summary>The time slices of <paramref name="container"/> since it started, which runs; null when its cgroup does not say (cgroup v1).</summary>
    public async Task<CpuSlices?> CpuSlicesAsync(string container, CancellationToken ct)
    {
        var output = await RunUncheckedAsync(["exec", container, "cat", "/sys/fs/cgroup/cpu.stat"], null, ct);
        return output.ExitCode == 0 ? CpuSlices.Parse(output.Stdout) : null;
    }

    /// <summary>
    /// Returns once <paramref name="container"/> reports healthy. Docker's own health check is the
    /// readiness test and its bound: a container that cannot get healthy turns <c>unhealthy</c>
    /// once its start period and retries run out, and one that exits says <c>die</c>; either throws
    /// quoting the container's log. The events are read from the start of the container's current
    /// life, so a change before this call is still seen; nothing here waits on a clock. A wait that
    /// is cancelled says what the container was doing.
    /// </summary>
    public async Task WaitHealthyAsync(string container, CancellationToken ct)
    {
        var state = await InspectAsync(container, ct) ?? throw new DockerException($"{container} does not exist");
        if (state.Health == "healthy") return;
        if (state.Health == "unhealthy" || state.State != "running") throw await NotHealthy(container, $"it is {state.State}, {state.Health}", ct);
        var start = new ProcessStartInfo(docker)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var arg in new[]
        {
            "events", "--since", state.StartedAt, "--filter", $"container={container}", "--filter", "event=health_status",
            "--filter", "event=die", "--filter", "event=destroy", "--format", "{{.Action}}",
        })
            start.ArgumentList.Add(arg);
        using var events = ProgramPath.Start(start);
        events.StandardInput.Close();
        var stderr = events.StandardError.ReadToEndAsync(ct);
        try
        {
            while (await events.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                switch (line.Trim())
                {
                    case "health_status: healthy":
                        return;
                    case "health_status: unhealthy" or "die" or "destroy":
                        throw await NotHealthy(container, $"docker reported {line.Trim()}", ct);
                }
            }
            throw new DockerException($"docker events for {container} ended before it was healthy: {(await stderr).Trim()}");
        }
        catch (OperationCanceledException e) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException($"{container} was not healthy when the wait for it was stopped; {await LastSeenAsync(container)}", e, ct);
        }
        finally
        {
            if (!events.HasExited) events.Kill();
        }
    }

    /// <summary>What <paramref name="container"/> is doing, for a wait already cancelled: asked with a bound of its own, since docker may be what hangs.</summary>
    private async Task<string> LastSeenAsync(string container)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var state = await InspectAsync(container, bound.Token);
            return state is { } seen ? (await NotHealthy(container, $"it is {seen.State}, {seen.Health}", bound.Token)).Message : "it no longer exists";
        }
        catch (Exception e) when (e is DockerException or OperationCanceledException)
        {
            return $"docker does not say why ({e.Message})";
        }
    }

    private async Task<DockerException> NotHealthy(string container, string why, CancellationToken ct)
    {
        var logs = await RunUncheckedAsync(["logs", "--tail", "20", container], null, ct);
        return new DockerException($"{container} is not healthy ({why}); its log ends:\n{(logs.Stdout + logs.Stderr).Trim()}");
    }

    private async Task<ProcessOutput> RunUncheckedAsync(IReadOnlyList<string> args, string? input, CancellationToken ct)
    {
        var hooks = input is null
            ? null
            : new ProcessHooks(
                Started: process =>
                {
                    process.StandardInput.Write(input);
                    process.StandardInput.Flush();
                },
                Exited: _ => { });
        try
        {
            return await BoundedProcess.RunAsync(Directory.GetCurrentDirectory(), [docker, .. args], BoundedProcess.DefaultMaxOutputBytes, ct,
                hooks: hooks);
        }
        catch (CheckUnreadableException e)
        {
            throw new DockerException(e.Message);
        }
        catch (OperationCanceledException e) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException($"docker {string.Join(' ', args.Take(2))} had not ended when it was stopped", e, ct);
        }
    }
}
