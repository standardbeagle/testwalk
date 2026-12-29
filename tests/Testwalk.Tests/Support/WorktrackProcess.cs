using System.Diagnostics;

namespace Testwalk.Tests;

/// <summary>
/// The <c>worktrack</c> this test run built, running as its own process (<c>dotnet exec</c> on
/// its assembly): a server, a worker, an MCP session or a one-shot command. Every line it writes
/// to stdout or stderr is kept, and a test waits for the line it expects as it arrives, never by
/// sleeping. <see cref="Kill"/> ends it as a machine losing power would (SIGKILL to its whole
/// tree); <see cref="Stop"/> is the SIGTERM a service manager sends.
/// </summary>
public sealed class WorktrackProcess : IAsyncDisposable
{
    // The tool's own build output, beside its own deps file: the test project's output resolves shared
    // framework assemblies (ASP.NET Core's logging) the tool's runtimeconfig does not name.
    public static readonly string Stem = Path.Combine(RepoFiles.Root, "src", "Testwalk", "bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, new DirectoryInfo(AppContext.BaseDirectory).Name, "testwalk");

    private readonly Process _process;
    private readonly List<string> _lines = [];
    private readonly Task _readers;
    private TaskCompletionSource _wrote = NewSignal();

    private WorktrackProcess(string name, Process process)
    {
        Name = name;
        _process = process;
        _readers = Task.WhenAll(Read(process.StandardOutput), Read(process.StandardError));
    }

    /// <summary>What the test calls it in its failure messages: <c>server</c>, <c>worker smoke-a</c>.</summary>
    public string Name { get; }

    /// <summary>
    /// Starts <c>worktrack <paramref name="args"/></c> with <paramref name="environment"/> added to
    /// this process's own, in <paramref name="workingDirectory"/> when one is given.
    /// </summary>
    public static WorktrackProcess Start(string name, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment,
        string? workingDirectory = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "exec", "--runtimeconfig", Stem + ".runtimeconfig.json", "--depsfile", Stem + ".deps.json", Stem + ".dll" })
            start.ArgumentList.Add(arg);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var (key, value) in environment) start.Environment[key] = value;
        var process = Process.Start(start) ?? throw new InvalidOperationException($"dotnet started no process for {name}");
        process.StandardInput.Close();
        return new WorktrackProcess(name, process);
    }

    /// <summary>Everything it wrote so far, one line each.</summary>
    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines) return [.. _lines];
        }
    }

    /// <summary>
    /// The first line from index <paramref name="from"/> on that <paramref name="match"/> accepts,
    /// with the index after it; waits for lines as they are written. Throws, quoting the output,
    /// when the process exits first or <paramref name="ct"/> fires.
    /// </summary>
    public async Task<(string Line, int Next)> UntilLine(Func<string, bool> match, int from, CancellationToken ct)
    {
        for (var at = from; ;)
        {
            Task wrote;
            lock (_lines)
            {
                for (; at < _lines.Count; at++)
                {
                    if (match(_lines[at])) return (_lines[at], at + 1);
                }
                wrote = _wrote.Task;
            }
            if (_readers.IsCompleted) throw new Xunit.Sdk.XunitException($"{Name} exited before the line the test waits for:\n{Tail()}");
            try
            {
                await Task.WhenAny(wrote, _readers).WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                throw new Xunit.Sdk.XunitException($"{Name} wrote no such line in time:\n{Tail()}");
            }
        }
    }

    /// <summary>Waits for the process to exit on its own and returns its exit code.</summary>
    public async Task<int> Exited(CancellationToken ct)
    {
        try
        {
            await _process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw new Xunit.Sdk.XunitException($"{Name} did not exit in time:\n{Tail()}");
        }
        await _readers;
        return _process.ExitCode;
    }

    /// <summary>SIGTERM, as systemd or a container runtime stops a service; returns its exit code.</summary>
    public async Task<int> Stop(CancellationToken ct)
    {
        if (!_process.HasExited) Signal(15);
        return await Exited(ct);
    }

    /// <summary>
    /// <paramref name="signal"/> to this process alone, its children left running: SIGKILL is the
    /// OOM killer or a lost machine taking the process and nothing else.
    /// </summary>
    public void SignalAlone(int signal)
    {
        if (!_process.HasExited) Signal(signal);
    }

    /// <summary>SIGKILL to the whole tree: nothing it was doing finishes or writes anything more.</summary>
    public async Task Kill()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
        await _readers;
    }

    /// <summary>The last lines it wrote, for a failure message.</summary>
    public string Tail(int lines = 60)
    {
        var all = Lines;
        return string.Join('\n', all.Skip(Math.Max(0, all.Count - lines)).Select(l => $"  {Name}| {l}"));
    }

    private void Signal(int signal)
    {
        if (OperatingSystem.IsWindows())
        {
            _process.Kill();   // no signals there: a kill is all there is
            return;
        }
        using var kill = Process.Start(new ProcessStartInfo("kill", [$"-{signal}", _process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))!;
        kill.WaitForExit();
    }

    private async Task Read(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            TaskCompletionSource wrote;
            lock (_lines)
            {
                _lines.Add(line);
                wrote = _wrote;
                _wrote = NewSignal();
            }
            wrote.TrySetResult();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        await Kill();
        _process.Dispose();
    }
}
