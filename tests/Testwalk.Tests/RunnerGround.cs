using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Engine;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// A repository holding a <c>worktrack-test.kdl</c> and a fake test runner, a HOME for the ledger
/// and a caller's reports directory, each a fresh temp directory. <see cref="FakeTests"/> stands in
/// for a framework: it writes a JUnit report of the tier's <c>cases-&lt;tier&gt;.txt</c>, exits 1 when
/// one failed, and leaves what it saw in the repository (its argv, its env contract, its pid, the
/// ledger) for the test to read after the run.
/// <para>The root directory is named for this test process (pid and start time), so a later
/// process can tell a ground whose owner was killed from one in use, and reap what it left on the
/// host's shared services (<see cref="ReapDeadGroundsAsync"/>).</para>
/// </summary>
public sealed class RunnerGround : IDisposable
{
    /// <summary>
    /// <c>sh tests.sh &lt;reports&gt; [args...]</c>. Each line of <c>cases-&lt;tier&gt;.txt</c> is
    /// <c>name passed|failed|skipped seconds</c>; a tier with no such file writes a report naming no test.
    /// Only the shell's builtins run in it, no <c>env</c> or <c>cp</c>: a process each is most of
    /// what the script costs (4.8 ms a run with them on a dev machine, 1.3 ms without, the shell's own
    /// start included), and it runs once per tier of every run these tests make.
    /// </summary>
    public const string FakeTests = """
        reports="$1"; shift
        tier="$TESTWALK_TEST_TIER"
        printf '%s\n' "$@" > "argv-$tier.txt"
        echo "$reports" > "reports-$tier.txt"
        export -p > "env-$tier.txt"
        # Git's sh on Windows numbers processes its own way, and says Windows' number here.
        if [ -r "/proc/$$/winpid" ]; then read -r pid < "/proc/$$/winpid"; else pid=$$; fi
        echo "$pid" > "pid-$tier.txt"
        read -r ledgers < ledger-dir.txt
        while IFS= read -r line || [ -n "$line" ]; do printf '%s\n' "$line"; done < "$ledgers/$TESTWALK_TEST_RUN.json" > "ledger-$tier.json"
        status=0
        {
          echo '<testsuites><testsuite name="s">'
          if [ -f "cases-$tier.txt" ]; then
            while read -r name outcome seconds; do
              case "$outcome" in
                passed) echo "<testcase classname=\"c\" name=\"$name\" time=\"$seconds\"/>" ;;
                failed) status=1; echo "<testcase classname=\"c\" name=\"$name\" time=\"$seconds\"><failure message=\"no\"/></testcase>" ;;
                skipped) echo "<testcase classname=\"c\" name=\"$name\" time=\"$seconds\"><skipped/></testcase>" ;;
              esac
            done < "cases-$tier.txt"
          fi
          echo '</testsuite></testsuites>'
        } > "$reports/results.xml"
        if [ -f "then-$tier.sh" ]; then . "./then-$tier.sh"; fi
        exit $status
        """;

    private RunnerGround(string root)
    {
        Root = root;
        Repo = Path.Combine(root, "repo");
        Home = Path.Combine(root, "home");
        Caller = Path.Combine(root, "caller");
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Home);
        Write("tests.sh", FakeTests);
        Write("ledger-dir.txt", Ledgers);
    }

    public string Root { get; }
    public string Repo { get; }
    public string Home { get; }
    public string Caller { get; }
    public string Ledgers => RunLedger.DirectoryUnder(Home);

    private const string RootPrefix = "worktrack-test-ground-";

    /// <summary>This process as a ground's root names its owner: <c>&lt;pid&gt;.&lt;start time&gt;</c>, the start time telling a reused pid apart.</summary>
    public static string OwnerTag { get; } = $"{System.Environment.ProcessId}.{RunProcesses.Host.Find(System.Environment.ProcessId)!.StartTime}";

    public static RunnerGround Create(string plan)
    {
        var ground = new RunnerGround(Path.Combine(HostSweep.SharedTemp, $"{RootPrefix}{OwnerTag}-{Guid.NewGuid():N}"));
        ground.Write(TestPlan.FileName, plan);
        return ground;
    }

    /// <summary>Whether the process an <see cref="OwnerTag"/> names is still the one running.</summary>
    public static bool OwnerAlive(string tag)
    {
        var parts = tag.Split('.');
        return parts.Length == 2 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var pid)
            && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var start)
            && RunProcesses.Host.Lives(new LedgerProcess(pid, start));
    }

    /// <summary>
    /// Reaps the grounds a killed test process left: every run in their ledgers whose runner (that
    /// process) is gone is torn down on <paramref name="services"/>, and a ground whose owner is gone
    /// and whose ledgers are all reaped is deleted. Returns a line per ground it touched.
    /// </summary>
    public static async Task<ImmutableArray<string>> ReapDeadGroundsAsync(ImmutableArray<HostService> services)
    {
        var lines = ImmutableArray.CreateBuilder<string>();
        foreach (var root in Directory.GetDirectories(HostSweep.SharedTemp, RootPrefix + "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(root)[RootPrefix.Length..];
            var owner = name.Split('-')[0];
            // A root named only by a guid is an older checkout's, whose owner it does not name.
            if (!owner.Contains('.', StringComparison.Ordinal) || OwnerAlive(owner)) continue;
            var ledgers = RunLedger.DirectoryUnder(Path.Combine(root, "home"));
            foreach (var reaped in await LedgerReaper.ReapDeadAsync(ledgers, services))
            {
                // Its checks were a fake BeagleTerm's.
                LedgerReaper.ChecksEnded(reaped);
                lines.Add($"{root}: reaped run {reaped.Run}{(reaped.Survivors.IsEmpty ? "" : $", {reaped.Survivors.Length} left")}");
            }
            if (!Directory.Exists(ledgers) || Directory.GetFiles(ledgers).Length == 0)
            {
                Directory.Delete(root, recursive: true);
                lines.Add($"{root}: deleted, its owner {owner} is gone");
            }
        }
        return lines.ToImmutable();
    }

    /// <summary>A tier block running the fake runner, with <paramref name="body"/> added.</summary>
    public static string Tier(string name, string body = "") =>
        $"tier \"{name}\" {{\n  run \"sh\" \"tests.sh\" \"{{reports}}\"\n  reports \"junit\"\n{body}}}\n";

    public void Write(string relative, string content)
    {
        var path = Path.Combine(Repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// Makes the repository a git repository and commits everything in it: a run's database
    /// template is named by git. The root commit is empty, its message <paramref name="project"/>,
    /// its author and date fixed, so every ground of one project has one root commit and so one
    /// project name: the runner keeps a project's newest three templates, so the templates these
    /// tests leave on the host's shared Postgres stay bounded by the projects they name.
    /// </summary>
    public void CommitAll(string project)
    {
        if (!Directory.Exists(Path.Combine(Repo, ".git")))
        {
            Git("init", "-q", "--initial-branch=main", "--template=");
            Git("commit", "-q", "--allow-empty", "-m", project);
        }
        Git("add", "-A");
        Git("commit", "-q", "--allow-empty", "-m", "ground");
    }

    // The identity and the dates are the environment's rather than the repository's config: no
    // process per setting, and a commit of the same tree and message is the same commit anywhere.
    private static readonly Dictionary<string, string> GitIdentity = new()
    {
        ["GIT_AUTHOR_NAME"] = "worktrack-test",
        ["GIT_AUTHOR_EMAIL"] = "test@worktrack.local",
        ["GIT_AUTHOR_DATE"] = "2026-01-01T00:00:00Z",
        ["GIT_COMMITTER_NAME"] = "worktrack-test",
        ["GIT_COMMITTER_EMAIL"] = "test@worktrack.local",
        ["GIT_COMMITTER_DATE"] = "2026-01-01T00:00:00Z",
    };

    public string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in GitIdentity) start.Environment[name] = value;
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("commit.gpgsign=false");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        var stdout = git.StandardOutput.ReadToEndAsync();
        var stderr = git.StandardError.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? stdout.Result : throw new InvalidOperationException($"git {string.Join(' ', args)} exited {git.ExitCode}: {stderr}");
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(string path, uint mode);

    /// <summary>
    /// Makes <paramref name="tier"/> hold once its report is written: it says so on a FIFO and waits
    /// for <see cref="HeldTier.Release"/>, so a test can look at the run's services while the run
    /// has them, at a known point and never after a sleep.
    /// </summary>
    public void HoldTier(string tier)
    {
        foreach (var fifo in new[] { $"running-{tier}.fifo", $"release-{tier}.fifo" })
        {
            if (MakeFifo(Path.Combine(Repo, fifo), Convert.ToUInt32("600", 8)) != 0)
                throw new InvalidOperationException($"mkfifo {fifo} failed: errno {Marshal.GetLastPInvokeError()}");
        }
        Write($"then-{tier}.sh", $"echo running > running-{tier}.fifo\nread -r go < release-{tier}.fifo\n");
    }

    /// <summary>Waits until a <see cref="HoldTier"/> tier is holding; fails quoting the run if it ends first.</summary>
    public async Task<HeldTier> UntilHeld(string tier, Task<RunnerOutput> run)
    {
        var running = Path.Combine(Repo, $"running-{tier}.fifo");
        // Opening a FIFO to read blocks until a writer opens it, so the open runs off this thread.
        var held = Task.Run(() => File.ReadAllText(running));
        if (await Task.WhenAny(held, run) == run)
        {
            await File.WriteAllTextAsync(running, "", CancellationToken.None);
            throw new InvalidOperationException($"the run ended before tier '{tier}' held:\n{await run}");
        }
        Assert.Equal("running\n", await held);
        return new HeldTier(Path.Combine(Repo, $"release-{tier}.fifo"), EnvContract(tier), run);
    }

    public void Cases(string tier, params string[] lines) => Write($"cases-{tier}.txt", string.Join('\n', lines) + "\n");

    public string Read(string relative) => File.ReadAllText(Path.Combine(Repo, relative));

    public bool Exists(string relative) => File.Exists(Path.Combine(Repo, relative));

    public string[] Argv(string tier) => File.ReadAllLines(Path.Combine(Repo, $"argv-{tier}.txt"));

    /// <summary>The <c>TESTWALK_TEST_*</c> variables the tier's process had.</summary>
    public Dictionary<string, string> EnvContract(string tier) => Exported(Read($"env-{tier}.txt"))
        .Where(v => v.Key.StartsWith("TESTWALK_TEST_", StringComparison.Ordinal)).ToDictionary();

    /// <summary>
    /// The variables in what <c>export -p</c> printed: <c>export NAME='value'</c> as dash prints it,
    /// or <c>export NAME="value"</c> as bash does as <c>sh</c>, a value running on over newlines
    /// inside its quotes. Throws on anything else.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> Exported(string text)
    {
        const string Export = "export ";
        var i = 0;
        while (i < text.Length)
        {
            if (string.CompareOrdinal(text, i, Export, 0, Export.Length) != 0)
                throw new InvalidOperationException($"`export -p` printed a line that is no export: {text[i..Math.Min(text.Length, i + 80)]}");
            i += Export.Length;
            var end = text.IndexOfAny(['=', '\n'], i);
            var name = text[i..end];
            var value = new System.Text.StringBuilder();
            for (i = end + (text[end] == '=' ? 1 : 0); text[i] != '\n'; )
            {
                switch (text[i])
                {
                    case '\'':
                        var close = text.IndexOf('\'', i + 1);
                        value.Append(text, i + 1, close - i - 1);
                        i = close + 1;
                        break;
                    case '"':
                        for (i++; text[i] != '"'; i++)
                        {
                            if (text[i] == '\\' && text[i + 1] is '$' or '`' or '"' or '\\' or '\n') i++;
                            value.Append(text[i]);
                        }
                        i++;
                        break;
                    case '\\':
                        value.Append(text[i + 1]);
                        i += 2;
                        break;
                    default:
                        value.Append(text[i++]);
                        break;
                }
            }
            i++;
            yield return new(name, value.ToString());
        }
    }

    public int Pid(string tier) => int.Parse(Read($"pid-{tier}.txt").Trim(), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Runs <c>worktrack test <paramref name="args"/></c> in this process, as Program.cs does.</summary>
    public Task<RunnerOutput> Run(params string[] args) => Run(new FakeTimeProvider(), args);

    public Task<RunnerOutput> Run(TimeProvider time, params string[] args) => Run(time, ScriptedPressure.Idle, args);

    /// <summary>Runs <c>worktrack test</c> on <paramref name="time"/>, the host's CPU pressure read from <paramref name="pressure"/>.</summary>
    public Task<RunnerOutput> Run(TimeProvider time, ICpuPressure pressure, params string[] args) => Run(time, pressure, CancellationToken.None, args);

    /// <summary>Runs <c>testwalk</c> until <paramref name="stop"/>, as SIGINT stops it.</summary>
    public Task<RunnerOutput> RunUntil(CancellationToken stop, params string[] args) => Run(new FakeTimeProvider(), ScriptedPressure.Idle, stop, args);

    private async Task<RunnerOutput> Run(TimeProvider time, ICpuPressure pressure, CancellationToken stop, params string[] args)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var exit = await TestCommand.RunAsync(args, Environment, Repo, time, pressure, stdout, stderr, deadline.Token,
            Terminal is { } told ? _ => told : null);
        return new RunnerOutput(exit, stdout.ToString(), stderr.ToString());
    }

    /// <summary>The file a scheduler would say this ground's runs' room in; null, no scheduler.</summary>
    public string? Room { get; set; }

    /// <summary>What this ground's runs tell their terminal; null, they have none.</summary>
    internal Notify.ProgramStatus? Terminal { get; set; }

    /// <summary>What a scheduler that starts a run again would set <c>TMAN_RESTART</c> to; null, it is a first start.</summary>
    public string? Restart { get; set; }

    /// <summary>The directory of a stand-in <c>tman</c> the runs take their slots from; null, none.</summary>
    public string? Tman { get; set; }

    /// <summary>Set to report this ground's runs as checks to the fake BeagleTerm <see cref="FakeBeagleTerm"/> puts in its HOME.</summary>
    public bool Checks { get; set; }

    private string? Environment(string name) => name switch
    {
        // Tests may themselves run under testwalk, inside whose runs nothing reports.
        Notify.CheckReporter.Variable or RunLedger.RunVariable when Checks => null,
        "HOME" => Home,
        TestRun.ReportsVariable => Caller,
        // A test's slots are its own: never the tman run the suite may be running in, never a hold on the host.
        Batching.RoomFile.Variable => Room,
        Batching.RoomFile.RestartVariable => Restart,
        "TESTWALK_TMAN" when Tman is null => "off",
        "TESTWALK_TMAN" or "TMAN_RUN_ID" when Tman is not null => null,
        "PATH" when Tman is not null => Tman + Path.PathSeparator + System.Environment.GetEnvironmentVariable(name),
        _ => System.Environment.GetEnvironmentVariable(name),
    };

    /// <summary>Whether <paramref name="pid"/> is gone, ending, or has a SIGKILL pending: what a teardown leaves of a process it killed.</summary>
    public static bool Ended(int pid) =>
        RunProcesses.Host.Find(pid) is not { } found || !RunProcesses.Host.Lives(found) || (OperatingSystem.IsLinux() && ProcFs.KillPending(pid));

    /// <summary>
    /// Windows counts a killed process as ended a moment before it lets go of its working directory, so there the delete is tried
    /// again, for 10 s at most. One that a run left behind holds it for longer, and still fails the test.
    /// </summary>
    public void Dispose()
    {
        for (var since = System.Diagnostics.Stopwatch.StartNew(); Directory.Exists(Root); Thread.Sleep(20))
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException) when (OperatingSystem.IsWindows() && since.Elapsed < TimeSpan.FromSeconds(10))
            {
                // Still held: tried again.
            }
        }
    }
}

/// <summary>A tier holding mid-run: its env contract, and the release that lets it end.</summary>
public sealed record HeldTier(string ReleaseFifo, Dictionary<string, string> Env, Task<RunnerOutput> Run)
{
    /// <summary>
    /// Lets the tier end and waits for its run, so a failed assertion never leaves a run writing into a ground being deleted.
    /// The FIFO is opened to read as well: to write alone waits for a reader, and a run that was stopped has none left.
    /// </summary>
    public async Task<RunnerOutput> Release()
    {
        await using var release = new FileStream(ReleaseFifo, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        await release.WriteAsync("go\n"u8.ToArray());
        await release.FlushAsync();
        return await Run;
    }
}

/// <summary>What one <c>worktrack test</c> returned: its exit, its stdout (the result JSON alone) and its stderr (its lines).</summary>
public sealed record RunnerOutput(int Exit, string Stdout, string Stderr)
{
    // The result is stdout's last line; the event lines before it are the failures told as they happened.
    public JsonElement Json => JsonDocument.Parse(Stdout.TrimEnd().Split('\n')[^1]).RootElement;

    public JsonElement[] Events => [.. Stdout.TrimEnd().Split('\n').SkipLast(1).Where(l => l.StartsWith('{')).Select(l => JsonDocument.Parse(l).RootElement)];

    public string Result => Json.GetProperty("result").GetString()!;

    public string[] Messages(string property = "findings") =>
        Json.TryGetProperty(property, out var list) ? [.. list.EnumerateArray().Select(f => f.GetProperty("message").GetString()!)] : [];

    public override string ToString() => $"exit {Exit}\nstdout:\n{Stdout}\nstderr:\n{Stderr}";
}

/// <summary>
/// The host's CPU pressure as a test scripts it: each reading is the next of its stall totals, then
/// the last again; a null total is a host without PSI. <see cref="Idle"/> never stalls.
/// </summary>
public sealed class ScriptedPressure(params TimeSpan?[] totals) : ICpuPressure
{
    private int _next;

    public static ICpuPressure Idle => new ScriptedPressure(TimeSpan.Zero);

    public TimeSpan? SomeTotal() => totals[Math.Min(Interlocked.Increment(ref _next) - 1, totals.Length - 1)];
}

/// <summary>The host's CPU pressure as <paramref name="total"/> has it at each reading, however many there are.</summary>
public sealed class LivePressure(Func<TimeSpan> total) : ICpuPressure
{
    public TimeSpan? SomeTotal() => total();
}

/// <summary>A clock that stands at the whole seconds written in a file, so that what a run starts (a build, a notify command) moves it on.</summary>
public sealed class FileClock(string file) : TimeProvider
{
    public override long TimestampFrequency => 1;

    public override long GetTimestamp() => long.Parse(File.ReadAllText(file), CultureInfo.InvariantCulture);
}

/// <summary>
/// A clock each call to which moves it on by the next of its advances, then by nothing; the call that marks the run's start takes none.
/// A tier's wall is the advance at its second call, so [0, 10 s, 0, 1 s] measures a tier at 10 s, then at 1 s.
/// </summary>
public sealed class ScriptedClock(params TimeSpan[] advances) : TimeProvider
{
    private long _ticks;
    private int _calls;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        var call = Interlocked.Increment(ref _calls) - 2;
        return Interlocked.Add(ref _ticks, call >= 0 && call < advances.Length ? advances[call].Ticks : 0);
    }
}
