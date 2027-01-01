using System.Collections.Immutable;
using System.Diagnostics;
using Testwalk.Engine;

namespace Testwalk.Runs;

/// <summary>
/// How a system owns the processes a run starts: each begins in a group of its own and only once the run's ledger names it,
/// every process that belongs to the run can be found, and all of them can be ended. What a system calls a group, and what
/// makes an orphan findable, is its implementation's; the ledger, the runner and the warm server ask here.
/// </summary>
public interface IRunProcesses
{
    /// <summary>What this host lacks to start a run's processes, or null.</summary>
    string? Missing();

    /// <summary>The host's CPU stall, which a tier's times are judged with; its readings are null where the system measures none.</summary>
    ICpuPressure CpuPressure { get; }

    /// <summary>The resident memory of every process below this one now, summed; null where the system's is not measured.</summary>
    long? ResidentBytes();

    /// <summary>The processor time of every process below this one that has ended; null where the system's is not measured.</summary>
    TimeSpan? EndedProcessorTime();

    /// <summary>From now on this process is a run's runner: what the run leaves behind stays findable until the result is disposed.</summary>
    IDisposable? Adopt();

    /// <summary>
    /// Makes <paramref name="start"/> begin in a group of its own, which nothing it starts outlives unseen: where the runner's
    /// death would not end it, it is held until <see cref="Release"/> and ends without running its program if the runner dies first.
    /// </summary>
    void Hold(ProcessStartInfo start);

    /// <summary>How the ledger names <paramref name="process"/>, just started with <see cref="Hold"/>; null when it is gone already.</summary>
    LedgerProcess? Started(Process process);

    /// <summary>The ledger names <paramref name="process"/> now, as <paramref name="recorded"/>: it runs its program.</summary>
    void Release(Process process, LedgerProcess recorded);

    /// <summary>The process <paramref name="pid"/> names now, or null when there is none.</summary>
    LedgerProcess? Find(int pid);

    /// <summary>Whether <paramref name="process"/> still runs, and its pid has not passed to another one.</summary>
    bool Lives(LedgerProcess process);

    /// <summary>Asks <paramref name="process"/> and its group to stop, which they may do in their own time; whether that reached them.</summary>
    bool AskToStop(LedgerProcess process);

    /// <summary>Kills <paramref name="process"/> and its group; <paramref name="ownRun"/> when this process is the runner that started it.</summary>
    void KillGroup(LedgerProcess process, bool ownRun);

    /// <summary>Kills <paramref name="process"/> and every process below it, whatever group it is in; returns those below it that may not have ended yet.</summary>
    IReadOnlyList<LedgerProcess> KillTree(LedgerProcess process);

    /// <summary>Kills every live process of the run, and returns those that are neither gone nor going.</summary>
    ImmutableArray<LedgerSurvivor> KillMembers(LedgerRecord record, bool own);
}

/// <summary>This host's <see cref="IRunProcesses"/>.</summary>
public static class RunProcesses
{
    public static IRunProcesses Host { get; } =
        OperatingSystem.IsWindows() ? new WindowsProcesses() : OperatingSystem.IsMacOS() ? new MacProcesses() : new LinuxProcesses();
}

/// <summary>
/// The most memory the run's processes held at once: <see cref="IRunProcesses.ResidentBytes"/>, sampled until this is disposed.
/// The first samples come quickly, so that a short run has some, and later ones a second apart. A page that two processes
/// share counts in both, and what a container holds is not seen.
/// </summary>
public sealed class PeakMemory : IAsyncDisposable
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sampling;
    private long _peak;

    public PeakMemory() => _sampling = Task.Run(SampleAsync);

    /// <summary>The peak so far; null when no sample saw a process, or the system's memory is not measured.</summary>
    public long? Bytes => Interlocked.Read(ref _peak) is > 0 and var peak ? peak : null;

    private async Task SampleAsync()
    {
        try
        {
            for (var pause = TimeSpan.FromMilliseconds(20); RunProcesses.Host.ResidentBytes() is { } now; pause = pause * 2 < Longest ? pause * 2 : Longest)
            {
                if (now > _peak) Interlocked.Exchange(ref _peak, now);
                await Task.Delay(pause, _stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // What was sampled until now could be far below the peak: no figure rather than a wrong one.
            Interlocked.Exchange(ref _peak, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _sampling;
        _stop.Dispose();
    }
}
