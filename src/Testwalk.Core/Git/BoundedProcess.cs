using System.Diagnostics;
using System.Text;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Git;

/// <summary>What one finished process printed.</summary>
public sealed record ProcessOutput(int ExitCode, string Stdout, string Stderr)
{
    /// <summary>All the process printed, both streams, for a predicate on it; never quoted whole to a reader (<see cref="Cited"/>).</summary>
    public string Printed => $"{Stdout}{Stderr}".TrimEnd();

    /// <summary>
    /// The exit and what the process printed, for a finding, a gate's detail or an error: whole while it
    /// is short, else its first and last parts and the file the whole is kept in (<see cref="ChildOutput"/>).
    /// <paramref name="name"/> names the file: the command or tool that ran.
    /// </summary>
    public string Cited(string name) => ChildOutput.Cite(ExitCode, Printed, name);
}

/// <summary>
/// What a caller does at the two moments only the process's runner sees. <see cref="Started"/> runs
/// once the process exists and before its standard input is closed, so a caller can record it and
/// then release it (the test runner's gate waits on a line of input). <see cref="Exited"/> runs once
/// the process has exited and before its output is read to the end, so a caller can end what it left
/// holding the output pipes (a background child) instead of waiting on them.
/// </summary>
public sealed record ProcessHooks(Action<Process> Started, Action<Process> Exited)
{
    /// <summary>May change how the process starts, once all else about it is set.</summary>
    public Action<ProcessStartInfo>? Starting { get; init; }
}

/// <summary>
/// One process, output bounded. The checks run git and a project's test command through this:
/// an answer read from a truncated stream is a wrong answer wearing the shape of a right one, so
/// output past the limit kills the process and refuses rather than parsing a prefix. The deadline
/// and the stall are the calling step's (the supervisor kills the whole check); a cancel kills the
/// process tree.
/// </summary>
public static class BoundedProcess
{
    public const long DefaultMaxOutputBytes = 64L * 1024 * 1024;

    public static async Task<ProcessOutput> RunAsync(
        string workingDirectory, IReadOnlyList<string> argv, long maxOutputBytes, CancellationToken ct,
        IReadOnlyCollection<string>? withoutVariables = null, IReadOnlyDictionary<string, string>? variables = null,
        ProcessHooks? hooks = null)
    {
        var start = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        for (var i = 1; i < argv.Count; i++) start.ArgumentList.Add(argv[i]);
        // Git must never wait for a credential prompt on a terminal.
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var name in withoutVariables ?? []) start.Environment.Remove(name);
        foreach (var (name, value) in variables ?? new Dictionary<string, string>()) start.Environment[name] = value;
        hooks?.Starting?.Invoke(start);

        Process process;
        try
        {
            process = ProgramPath.Start(start);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new CheckUnreadableException($"cannot run '{argv[0]}' in {workingDirectory}: {e.Message}");
        }

        using (process)
        {
            try
            {
                hooks?.Started(process);
            }
            finally
            {
                process.StandardInput.Close();
            }
            using var kill = ct.Register(() => End(process));
            try
            {
                var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, maxOutputBytes, process, argv, ct);
                var stderr = ReadBoundedAsync(process.StandardError.BaseStream, maxOutputBytes, process, argv, ct);
                if (hooks is not null)
                {
                    await process.WaitForExitAsync(ct);
                    hooks.Exited(process);
                }
                await Task.WhenAll(stdout, stderr);
                await process.WaitForExitAsync(ct);
                return new ProcessOutput(process.ExitCode, await stdout, await stderr);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // A read's own cancel can end this method before the kill callback above has run, and leaving
                // disposes that registration: a process still running here would outlive its cancel.
                End(process);
                throw;
            }
        }
    }

    // Runs where a cancel is told, on a signal's or a timer's thread, where a throw would abort the process.
    private static void End(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // It ended meanwhile, or something below it may not be killed: a run's teardown finds and names that one.
        }
    }

    private static async Task<string> ReadBoundedAsync(
        Stream stream, long max, Process process, IReadOnlyList<string> argv, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max)
            {
                process.Kill(entireProcessTree: true);
                throw new CheckUnreadableException(
                    $"'{string.Join(' ', argv)}' printed more than {max} bytes; refusing to answer from a partial read");
            }
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
