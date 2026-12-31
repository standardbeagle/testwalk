using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Testwalk.Reports;
using Testwalk.Git;
using Testwalk.Runs;

namespace Testwalk.Engine;

/// <summary>
/// Starts the run's processes (its builds, its tiers, its warm server) so that none can outlive the
/// runner without its ledger naming it. Each starts in its own session, so its whole process group
/// can be killed at once and a Ctrl-C at the terminal reaches only the runner, which tears down; and
/// each is recorded by pid and start time before it is let go.
///
/// <para>How a process gets a group of its own, and how it is kept from running before the ledger names it, is the system's
/// (<see cref="IRunProcesses"/>). On Linux and macOS a program that calls <c>setsid(2)</c> starts first rather than a
/// P/Invoke: .NET's <see cref="System.Diagnostics.Process"/> has no hook between fork and exec, and
/// forking from managed code to call <c>setsid()</c> there is unsafe in a multi-threaded runtime
/// (only async-signal-safe calls may run between fork and exec) and would bypass the runtime's
/// reaping of the child. A child .NET starts is never a process-group leader, so that program
/// calls <c>setsid()</c> and execs in the same pid without forking, and the pid recorded is the
/// group's id.</para>
///
/// <para>There the command does not start until the ledger names it. The program execs a gate shell
/// that reads one line of input before exec'ing the command: the runner records the pid, then writes
/// the line. A runner killed in between closes the gate's input, and the gate exits without ever
/// running the command, so the window in which an unrecorded process could outlive the runner is
/// none. On Windows nothing outlives the runner, recorded or not.</para>
///
/// <para>Every process's output, as it is kept, passes <see cref="CredentialScan"/> here, named by
/// the label its caller gives it: this is the one door the run's processes pass.</para>
/// </summary>
public sealed class LedgeredProcesses(RunLedger ledger, string workingDirectory, CredentialScan scan, string runDirectory)
{
    /// <summary>How long a killed process may take to be gone (one that waits for a disk, say) before the cancel is thrown all the same.</summary>
    private static readonly TimeSpan EndWait = TimeSpan.FromSeconds(2);

    /// <summary>Where the batches these processes run in have their temporary directories, in the same ledger.</summary>
    public Batching.BatchTemp Temps { get; } = new(ledger);

    /// <summary>For a test: runs once a cancel has killed the command's tree and before anything is told of the cancel.</summary>
    internal Action? Killed { get; init; }

    /// <summary>
    /// Runs <paramref name="argv"/> in the repository with this process's environment, less every
    /// <c>TESTWALK_TEST_*</c> variable it inherited, plus colour off (<see cref="PlainOutput"/>), then <paramref name="variables"/>, output bounded, and returns what it printed once it and every
    /// process it left in its group are gone. A cancel ends it with everything below it, a session of its own or not
    /// (<see cref="IRunProcesses.KillTree"/>), and is thrown once they have ended, whatever exit the kill gave the command. A program the host lacks is
    /// <see cref="CheckToolMissingException"/>, found as a shell standing in the repository would.
    /// <paramref name="label"/> names it to the credentials scan (<c>tier 'unit'</c>), never by its
    /// argv, which may carry a secret.
    /// </summary>
    public async Task<ProcessOutput> RunAsync(string label, ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        var program = Program(argv);
        LedgerProcess? recorded = null;
        var hooks = new ProcessHooks(
            Started: process => recorded = Release(process, argv),
            // What the command left in its group (a background child holding the output pipes) ends
            // with it, so the output reaches its end and nothing outlives the step that made it.
            Exited: _ => RunProcesses.Host.KillGroup(recorded!, ownRun: true)) { Starting = RunProcesses.Host.Hold };
        // The tree goes first, while the command still stands above it: once that is dead nothing says whose its children were.
        using var kill = new CancellationTokenSource();
        IReadOnlyList<LedgerProcess> below = [];
        await using var stopped = ct.Register(() =>
        {
            try
            {
                if (recorded is not null) below = RunProcesses.Host.KillTree(recorded);
                Killed?.Invoke();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Told on a signal's or a timer's thread, where a throw would abort the process. The teardown kills what is left.
            }
            finally
            {
                kill.Cancel();
            }
        });
        ProcessOutput output;
        try
        {
            output = await BoundedProcess.RunAsync(workingDirectory, [program, .. argv.AsSpan()[1..]], BoundedProcess.DefaultMaxOutputBytes, kill.Token,
                [CheckCli.InputVariable, Runs.EarlierNames.Of(CheckCli.InputVariable)!, .. InheritedContract()], Runs.EarlierNames.WithEarlier(PlainOutput.Under(variables)).ToImmutableDictionary(), hooks);
            // The kill is seen as an exit before the cancel is, now and then: an exit we gave it is no answer of the command's.
            await stopped.DisposeAsync();
            kill.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await stopped.DisposeAsync();
            var since = Stopwatch.StartNew();
            while (since.Elapsed < EndWait && ((recorded is not null && RunProcesses.Host.Lives(recorded)) || below.Any(RunProcesses.Host.Lives)))
                await Task.Delay(10, CancellationToken.None);
            throw;
        }
        scan.Text($"the output of {label}", output.Stdout + "\n" + output.Stderr);
        return output;
    }

    /// <summary>
    /// Starts <paramref name="argv"/> to run beside the tiers (the warm server): recorded and gated
    /// as <see cref="RunAsync"/>'s processes are, its output drained as it comes, so a pipe that
    /// fills never stops it, into a file of the run's directory (<see cref="RunningProcess"/>).
    /// </summary>
    public RunningProcess Start(string label, ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables)
    {
        var start = new ProcessStartInfo(Program(argv))
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var arg in argv.AsSpan()[1..]) start.ArgumentList.Add(arg);
        start.Environment.Remove(CheckCli.InputVariable);
        start.Environment.Remove(Runs.EarlierNames.Of(CheckCli.InputVariable)!);
        foreach (var inherited in InheritedContract()) start.Environment.Remove(inherited);
        foreach (var (name, value) in Runs.EarlierNames.WithEarlier(PlainOutput.Under(variables))) start.Environment[name] = value;
        RunProcesses.Host.Hold(start);

        Process process;
        try
        {
            process = ProgramPath.Start(start);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new CheckUnreadableException($"cannot run '{argv[0]}' in {workingDirectory}: {e.Message}");
        }
        LedgerProcess recorded;
        try
        {
            recorded = Release(process, argv);
        }
        catch (CheckUnreadableException)
        {
            // The gate ended before it was recorded, so nothing of it runs; only the handle is left.
            process.Dispose();
            throw;
        }
        finally
        {
            process.StandardInput.Close();
        }
        var output = Path.Combine(runDirectory, $"running-{Interlocked.Increment(ref _running)}.log");
        return new RunningProcess(process, recorded, output, () => scan.File($"the output of {label}", output));
    }

    /// <summary>
    /// Starts a driver (<see cref="Drivers.DriverClient"/>): recorded and gated as every process of the run is,
    /// with its stdin left open for requests and its stdout read line by line for replies; its stderr is
    /// drained as it comes into a file of the run's directory and scanned for the run's secrets once it ends.
    /// </summary>
    public DriverProcess StartDriver(string label, ImmutableArray<string> argv, IReadOnlyDictionary<string, string> variables)
    {
        var start = new ProcessStartInfo(Program(argv))
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in argv.AsSpan()[1..]) start.ArgumentList.Add(arg);
        start.Environment.Remove(CheckCli.InputVariable);
        start.Environment.Remove(Runs.EarlierNames.Of(CheckCli.InputVariable)!);
        foreach (var inherited in InheritedContract()) start.Environment.Remove(inherited);
        foreach (var (name, value) in Runs.EarlierNames.WithEarlier(PlainOutput.Under(variables))) start.Environment[name] = value;
        RunProcesses.Host.Hold(start);
        Process process;
        try
        {
            process = ProgramPath.Start(start);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new CheckUnreadableException($"cannot run '{argv[0]}' in {workingDirectory}: {e.Message}");
        }
        LedgerProcess recorded;
        try
        {
            recorded = Release(process, argv);
        }
        catch (CheckUnreadableException)
        {
            process.Dispose();
            throw;
        }
        var stderr = Path.Combine(runDirectory, $"driver-{Interlocked.Increment(ref _running)}.log");
        return new DriverProcess(process, recorded, stderr, text => scan.Text($"the output of {label}", text));
    }

    private int _running;

    private string Program(ImmutableArray<string> argv) =>
        ProgramPath.Resolve(argv[0], workingDirectory, Environment.GetEnvironmentVariable("PATH"))
            ?? throw new CheckToolMissingException(ProgramPath.IsPath(argv[0])
                ? $"'{argv[0]}' is not an executable file in {workingDirectory}"
                : HostTools.NotOnPath(argv[0]));

    // Records the process in the ledger, then lets it run the command.
    private LedgerProcess Release(Process process, ImmutableArray<string> argv)
    {
        var recorded = RunProcesses.Host.Started(process)
            ?? throw new CheckUnreadableException($"'{argv[0]}' (pid {process.Id}) ended before its gate read its input");
        ledger.Add(recorded);
        RunProcesses.Host.Release(process, recorded);
        return recorded;
    }

    /// <summary>
    /// The env contract's variables this process itself was given: a runner inside another run's
    /// tier (the runner's own tests) inherits that run's. The contract is the run's alone, so none
    /// reaches a process of this run; each gets only what this run sets.
    /// </summary>
    private static IEnumerable<string> InheritedContract() =>
        Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(name => name.StartsWith(ContractPrefix, StringComparison.Ordinal)
                || name.StartsWith(Runs.EarlierNames.Of(ContractPrefix)!, StringComparison.Ordinal));

    /// <summary>The prefix every variable of the env contract carries (<c>TESTWALK_TEST_RUN</c>, <c>TESTWALK_TEST_PG_HOST</c>, ...).</summary>
    public const string ContractPrefix = "TESTWALK_TEST_";
}

/// <summary>
/// A process of the run that runs until it is stopped. Its stdout and stderr are written as they come
/// into one file of the run's directory, so it never blocks on a full pipe and its memory stays bounded
/// however much it prints, while a finding can still state all of it. <see cref="Exited"/> completes,
/// with the exit code, once it has exited, whatever it left in its group is killed, and its output has
/// ended.
/// </summary>
public sealed class RunningProcess
{
    private readonly Process _process;
    private readonly LedgerProcess _recorded;
    private readonly FileStream _output;
    private readonly string _outputPath;
    private readonly Action _ended;
    // Guards the handle against its dispose: HasExited may read it from any thread while WaitAsync ends.
    private readonly object _handle = new();
    private bool _disposed;

    internal RunningProcess(Process process, LedgerProcess recorded, string outputPath, Action ended)
    {
        _process = process;
        _recorded = recorded;
        _outputPath = outputPath;
        _output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _ended = ended;
        Exited = WaitAsync();
    }

    public int Pid => _recorded.Pid;

    public Task<int> Exited { get; }

    /// <summary>
    /// Whether the process has exited, from the moment the runtime reaped it. <see cref="Exited"/>
    /// completes later, on the thread pool, once its group is killed and its output has ended, and on a
    /// loaded host that trails the exit by as long as the pool is behind: when the process died is
    /// asked here, and <see cref="Exited"/> is awaited for what it left.
    /// </summary>
    public bool HasExited
    {
        get
        {
            lock (_handle) return _disposed || _process.HasExited;
        }
    }

    /// <summary>Asks the process's group to stop; whether that reached it.</summary>
    public bool AskToStop() => RunProcesses.Host.AskToStop(_recorded);

    /// <summary>SIGKILL to the process's group, unless the pid has passed to another process.</summary>
    public void Kill() => RunProcesses.Host.KillGroup(_recorded, ownRun: true);

    /// <summary>The exit, or that it still runs, and what it printed, as a finding states a process: cut past <see cref="ChildOutput.ExcerptBytes"/>, the whole kept (<see cref="ProcessOutput.Cited"/>).</summary>
    public string Cited()
    {
        lock (_output)
        {
            if (_output.CanWrite) _output.Flush();
        }
        using var file = new FileStream(_outputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file, Encoding.UTF8);
        var text = reader.ReadToEnd();
        return Exited.IsCompletedSuccessfully ? new ProcessOutput(Exited.Result, text, "").Cited(Name) : "still running: " + ChildOutput.Quote(text.TrimEnd(), Name);
    }

    // The kept copy of a cut output is named after the run's own output file.
    private string Name => Path.GetFileNameWithoutExtension(_outputPath);

    private async Task<int> WaitAsync()
    {
        try
        {
            var stdout = DrainAsync(_process.StandardOutput.BaseStream);
            var stderr = DrainAsync(_process.StandardError.BaseStream);
            // No cancel: the run's teardown kills the group, and this wait ends with it.
            await _process.WaitForExitAsync(CancellationToken.None);
            // A background child it left holding the pipes would keep the drains open past its exit.
            Kill();
            await Task.WhenAll(stdout, stderr);
            lock (_output) _output.Dispose();
            _ended();
            return _process.ExitCode;
        }
        finally
        {
            lock (_handle)
            {
                _disposed = true;
                _process.Dispose();
            }
        }
    }

    private async Task DrainAsync(Stream stream)
    {
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, CancellationToken.None)) > 0)
            lock (_output) _output.Write(chunk, 0, read);
    }
}

/// <summary>
/// A driver the run started: requests go to its stdin, replies come from its stdout a line at a time, and
/// what it prints on stderr goes, as it comes, into a file of the run's directory.
/// </summary>
public sealed class DriverProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly LedgerProcess _recorded;
    private readonly string _stderrPath;
    private readonly Action<string> _scan;
    private readonly Task _stderr;
    private readonly FileStream _stderrFile;

    internal DriverProcess(Process process, LedgerProcess recorded, string stderrPath, Action<string> scan)
    {
        _process = process;
        _recorded = recorded;
        _stderrPath = stderrPath;
        _scan = scan;
        _stderrFile = new FileStream(stderrPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _stderr = DrainAsync(process.StandardError.BaseStream);
    }

    public int Pid => _recorded.Pid;

    public async Task SendAsync(string line, CancellationToken ct)
    {
        await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
        await _process.StandardInput.FlushAsync(ct);
    }

    /// <summary>The next line on its stdout; null once it has closed its stdout (it exited).</summary>
    public async Task<string?> ReadLineAsync(CancellationToken ct) => await _process.StandardOutput.ReadLineAsync(ct);

    /// <summary>What it printed on stderr so far.</summary>
    public string Stderr()
    {
        lock (_stderrFile)
        {
            if (_stderrFile.CanWrite) _stderrFile.Flush();
        }
        using var file = new FileStream(_stderrPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Closes its stdin, waits for it to exit (or kills its group when <paramref name="ct"/> fires), and returns its exit.</summary>
    public async Task<int> CloseAsync(CancellationToken ct)
    {
        try { _process.StandardInput.Close(); }
        catch (IOException) { }
        try
        {
            await _process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            KillTree();
            await _process.WaitForExitAsync(CancellationToken.None);
        }
        Kill();
        await StderrEndedAsync();
        _scan(Stderr());
        return _process.ExitCode;
    }

    public void Kill() => RunProcesses.Host.KillGroup(_recorded, ownRun: true);

    // Stopped in the middle: what its tests started goes with it, in whatever session it is.
    private void KillTree() => RunProcesses.Host.KillTree(_recorded);

    public async ValueTask DisposeAsync()
    {
        // One that ended by itself, a crash among them, may have left its tool running in its group.
        if (_process.HasExited) Kill();
        else KillTree();
        try { await _process.WaitForExitAsync(CancellationToken.None); } catch (InvalidOperationException) { }
        try { await StderrEndedAsync(); } catch (IOException) { }
        _process.Dispose();
    }

    private static readonly TimeSpan StderrWait = TimeSpan.FromSeconds(5);

    // The driver and its group are gone, so its stderr ends now, unless a process that left the group holds it open. That
    // one is found by the run's mark at the teardown, which a wait for it here would never let come.
    private async Task StderrEndedAsync()
    {
        lock (_stderrFile)
        {
            if (!_stderrFile.CanWrite) return;
        }
        try
        {
            await _stderr.WaitAsync(StderrWait);
        }
        catch (TimeoutException)
        {
            lock (_stderrFile) _stderrFile.Write("\ntestwalk: a process that left the driver's group still holds its stderr; it ends with the run\n"u8);
            _ = _stderr.ContinueWith(static read => read.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        finally
        {
            lock (_stderrFile) _stderrFile.Dispose();
        }
    }

    private async Task DrainAsync(Stream stream)
    {
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, CancellationToken.None)) > 0)
            lock (_stderrFile)
            {
                if (_stderrFile.CanWrite) _stderrFile.Write(chunk, 0, read);
            }
    }
}
