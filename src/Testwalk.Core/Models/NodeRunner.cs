using System.Collections.Immutable;
using Testwalk.Engine;
using Testwalk.Git;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Models;

/// <summary>
/// Runs a models tier's nodes and gives back one answer for each: what its command printed, and its exit. Each node's command is a process of its
/// own. What an answer means, and when a model gives its room back, is the tier's (<see cref="ModelsTier"/>).
/// </summary>
internal sealed class NodeRunner(LedgeredProcesses processes, string tier, Func<string, string?> environment) : IDisposable
{
    // One fetch of TLC's jar, whichever models ask for it.
    private readonly SemaphoreSlim _jar = new(1, 1);

    /// <summary>
    /// Whether the node runs a container. Ending the command that started one does not end the container, which would hold its memory
    /// while the scheduler took that for given back: such a node comes to its end.
    /// </summary>
    private static bool HoldsContainer(ModelCheck check) =>
        (check.Tool, check.Command) is (ModelCheck.Tlc, _) or (ModelCheck.Statewalk, "tlc") or (ModelCheck.Kw, "verify");

    /// <summary>Has ready what the node's command needs of this host, which may take a while; what is missing is thrown, before anything is started.</summary>
    public async Task PrepareAsync(ModelCheck check, IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        RequireDocker(check, variables.TryGetValue("PATH", out var tierPath) ? tierPath : environment("PATH"));
        if (check.Tool != ModelCheck.Tlc) return;
        await _jar.WaitAsync(ct);
        try
        {
            await TlcContainer.EnsureJarAsync(TlcContainer.JarPath(HostTools.Home(environment) ?? Path.GetTempPath()), ct);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new CheckUnreadableException($"tlc {check.Model}: tla2tools.jar is not cached and could not be fetched: {e.Message}");
        }
        finally
        {
            _jar.Release();
        }
    }

    /// <summary>
    /// The node's answer to <paramref name="argv"/>. <paramref name="now"/> stops it where it is, unless it runs a container; <paramref name="ct"/>
    /// stops any. Either is thrown.
    /// </summary>
    public async Task<ProcessOutput> RunAsync(ModelCheck check, ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables,
        CancellationToken now, CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(HoldsContainer(check) ? CancellationToken.None : now, ct);
        return await processes.RunAsync($"tier '{tier}' {check.Tool} {check.Command}", argv, variables, either.Token);
    }

    /// <summary>TLC runs in a container: without docker its nodes say what is missing, and what to do without it, before anything is started.</summary>
    private static void RequireDocker(ModelCheck check, string? path)
    {
        if (!HoldsContainer(check) || check.Tool == ModelCheck.Kw || DockerCli.Find(path) is not null) return;
        throw new CheckToolMissingException($"{check.Id}: {HostTools.NotOnPath("docker")}. TLC runs in a container"
            + (check.Tool == ModelCheck.Statewalk
                ? $"; without docker, take this node out: `statewalk check` explores the same states, and TLC is the second opinion"
                : ""));
    }

    public void Dispose() => _jar.Dispose();
}
