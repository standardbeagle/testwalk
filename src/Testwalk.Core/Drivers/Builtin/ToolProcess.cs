using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;

namespace Testwalk.Drivers.Builtin;

/// <summary>
/// A test tool a built-in driver runs: its stdout and stderr read line by line as they come, so each test's
/// result reaches testwalk while the tool still runs. It runs in the driver's own process group, which
/// testwalk's ledger names, so a run's teardown ends it with the driver.
/// </summary>
public static partial class ToolProcess
{
    /// <summary>
    /// The bytes one argument may hold, well under Linux's MAX_ARG_STRLEN (131,072): a run of thousands of tests
    /// named in one argument (ctest's <c>-R</c>, gtest's <c>--gtest_filter</c>) fails to start with E2BIG,
    /// "Argument list too long" (lci-cpp's 2,932 CTest names, 2026-12-17).
    /// </summary>
    public const int ArgumentBudget = 100_000;

    /// <summary><paramref name="items"/> in order, cut into runs whose <paramref name="cost"/> sums to at most <paramref name="budget"/> (default <see cref="ArgumentBudget"/>; an item over it alone).</summary>
    public static IEnumerable<ImmutableArray<string>> Chunks(IEnumerable<string> items, Func<string, int> cost, int budget = ArgumentBudget)
    {
        var chunk = ImmutableArray.CreateBuilder<string>();
        var used = 0;
        foreach (var item in items)
        {
            var c = cost(item);
            if (chunk.Count > 0 && used + c > budget)
            {
                yield return chunk.ToImmutable();
                chunk.Clear();
                used = 0;
            }
            chunk.Add(item);
            used += c;
        }
        if (chunk.Count > 0) yield return chunk.ToImmutable();
    }

    public sealed record Result(int ExitCode, string Stdout, string Stderr)
    {
        public string Printed => (Stdout + Stderr).TrimEnd();
    }

    /// <summary>Runs <paramref name="argv"/> in <paramref name="directory"/>; <paramref name="onLine"/> sees each stdout line (and stderr's, when <paramref name="stderrToo"/>).</summary>
    public static async Task<Result> RunAsync(IReadOnlyList<string> argv, string directory, Func<string, Task>? onLine, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null, bool stderrToo = false, long maxKept = 8 * 1024 * 1024)
    {
        var start = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in argv.Skip(1)) start.ArgumentList.Add(arg);
        start.Environment["NO_COLOR"] = "1";
        start.Environment["FORCE_COLOR"] = "0";
        if (env is not null) foreach (var (k, v) in env) start.Environment[k] = v;
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException($"{argv[0]} did not start");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException($"cannot run {argv[0]} in {directory}: {e.Message}");
        }
        using (process)
        {
            process.StandardInput.Close();
            var (stdout, stderr) = (new StringBuilder(), new StringBuilder());
            var gate = new SemaphoreSlim(1, 1);
            async Task Pump(StreamReader reader, StringBuilder kept, bool report)
            {
                while (await reader.ReadLineAsync(CancellationToken.None) is { } raw)
                {
                    // Tools that colour their output whatever NO_COLOR says (dotnet test's terminal logger) are read plain.
                    var line = Plain(raw);
                    if (kept.Length < maxKept) kept.AppendLine(line);
                    if (report && onLine is not null)
                    {
                        await gate.WaitAsync(CancellationToken.None);
                        try { await onLine(line); }
                        finally { gate.Release(); }
                    }
                }
            }
            var pumps = Task.WhenAll(Pump(process.StandardOutput, stdout, true), Pump(process.StandardError, stderr, stderrToo));
            using (ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }))
            {
                await process.WaitForExitAsync(CancellationToken.None);
                await pumps;
            }
            ct.ThrowIfCancellationRequested();
            return new Result(process.ExitCode, stdout.ToString(), stderr.ToString());
        }
    }

    /// <summary>Runs and returns stdout, failing with what it printed when it exits otherwise than <paramref name="ok"/> allows.</summary>
    public static async Task<string> OutputAsync(IReadOnlyList<string> argv, string directory, CancellationToken ct, Func<int, bool>? ok = null,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var result = await RunAsync(argv, directory, null, ct, env);
        if (!(ok ?? (c => c == 0))(result.ExitCode))
            throw new InvalidOperationException($"'{string.Join(' ', argv)}' exited {result.ExitCode}: {Tail(result.Printed)}");
        return result.Stdout;
    }

    /// <summary><paramref name="text"/> without ANSI escape sequences and the control characters XML cannot carry.</summary>
    public static string Plain(string text) =>
        text.Contains('\u001b') || text.Any(c => c < ' ' && c is not ('\t' or '\n' or '\r')) ? Controls().Replace(Escapes().Replace(text, ""), "") : text;

    [System.Text.RegularExpressions.GeneratedRegex(@"\u001b(\[[0-9;?]*[ -/]*[@-~]|\][^\u0007\u001b]*(\u0007|\u001b\\)|[@-Z\\-_])")]
    private static partial System.Text.RegularExpressions.Regex Escapes();

    [System.Text.RegularExpressions.GeneratedRegex(@"[\u0000-\u0008\u000b\u000c\u000e-\u001f]")]
    private static partial System.Text.RegularExpressions.Regex Controls();

    /// <summary>
    /// Whether a tool's exit says it was killed from outside with SIGKILL (128 + 9), as the OOM killer and a memory
    /// limit kill: nothing about its tests, which it never got to run.
    /// </summary>
    public static bool KilledFromOutside(int exitCode) => exitCode == 137;

    public static string Tail(string text, int max = 2000) => text.Length <= max ? text : "…" + text[^max..];

    public static ImmutableArray<string> Lines(string text) => [.. text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)];
}
