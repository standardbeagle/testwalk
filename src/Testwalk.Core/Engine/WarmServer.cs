using System.Collections.Immutable;
using System.Globalization;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Config;

namespace Testwalk.Engine;

/// <summary>How a start of the warm server ended: ready to serve, or a check-shaped failure with the server stopped.</summary>
public sealed record ServeStart(WarmServer? Server, CheckResult Result);

/// <summary>
/// The project's <c>serve</c>, started once for every tier that needs it, on a free loopback port
/// the runner picks. Its process is the run's like any other (<see cref="LedgeredProcesses"/>), so a
/// teardown or a reap kills it whatever became of the runner.
///
/// <para>Readiness. The events a separate process offers are its exit and its answers; the moment
/// the server starts listening is not one (no file, signal or descriptor of ours changes when
/// another process calls <c>listen</c>). So until the port accepts, a connect is refused at once
/// and has to be tried again, and so does an answer that is not 2xx (a server warming up answers
/// 503). Each try after the first waits <c>ready-every</c>, the plan's back-off; once a connect is
/// accepted the request waits on the server's answer, not on a clock. Every wait is raced against
/// the process's exit, which fails the start at once quoting its output, and against the setup
/// budget's deadline, which fails it as not ready. Both timers go through <see cref="WakeTimer"/>,
/// the one timer to an instant.</para>
/// </summary>
public sealed class WarmServer
{
    public const string AppUrlVariable = "TESTWALK_TEST_APP_URL";

    private readonly ServePlan _plan;

    private WarmServer(ServePlan plan, RunningProcess process, string url)
    {
        _plan = plan;
        Process = process;
        Url = url;
    }

    public RunningProcess Process { get; }

    /// <summary>The server's base URL, <c>http://127.0.0.1:&lt;port&gt;</c>.</summary>
    public string Url { get; }

    /// <summary>
    /// Picks a free loopback port, adds <c>{app.port}</c>, <c>{app.url}</c> and
    /// <see cref="AppUrlVariable"/> to <paramref name="values"/>, starts the server with its
    /// <c>env</c> expanded, and waits until <c>GET &lt;ready&gt;</c> answers 2xx, it exits, or
    /// <paramref name="deadline"/> passes. A server that does not become ready is stopped before
    /// this returns.
    /// </summary>
    public static async Task<ServeStart> StartAsync(ServePlan plan, RunValues values, LedgeredProcesses processes, string run,
        TimeProvider time, DateTimeOffset deadline, Duration setupBudget, CancellationToken ct)
    {
        var port = LoopbackPort.Pick();
        var url = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";
        values.Provide(TestService.Serve,
            new Dictionary<string, string> { ["app.port"] = port.ToString(CultureInfo.InvariantCulture), ["app.url"] = url },
            new Dictionary<string, string> { [AppUrlVariable] = url });

        var placeholders = values.Placeholders(reports: null);
        ImmutableArray<string> argv = [.. plan.Command.Argv.Select(a => TierCommand.Replace(a, placeholders))];
        var variables = new Dictionary<string, string>(StringComparer.Ordinal) { [RunLedger.RunVariable] = run };
        foreach (var (name, value) in plan.Environment) variables[name] = TierCommand.Replace(value, placeholders);

        var process = processes.Start("serve", argv, variables);
        var server = new WarmServer(plan, process, url);
        var failure = await server.UntilReadyAsync(time, deadline, setupBudget, ct);
        if (failure is null) return new ServeStart(server, CheckResult.Pass.Clean);
        await server.StopAsync(time, ct);
        return new ServeStart(null, failure);
    }

    /// <summary>
    /// Asks the server's group to stop (SIGTERM; Ctrl-Break on Windows), then kills it once <c>stop-grace</c> passes without its exit;
    /// whether it had to be killed. Returns once it has exited and its output has ended.
    /// </summary>
    public async Task<bool> StopAsync(TimeProvider time, CancellationToken ct)
    {
        if (Process.Exited.IsCompleted) return false;
        if (!Process.AskToStop())
        {
            Process.Kill();
            await Process.Exited;
            return true;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var grace = WakeTimer.At(time, time.GetUtcNow() + _plan.StopGrace, stop.Token);
        var killed = await Task.WhenAny(Process.Exited, grace) != Process.Exited;
        await stop.CancelAsync();
        ct.ThrowIfCancellationRequested();
        if (killed) Process.Kill();
        await Process.Exited;
        return killed;
    }

    /// <summary>What the start's line names: the server's command.</summary>
    public static string Command(ServePlan plan) => string.Join(' ', plan.Command.Argv);

    private async Task<CheckResult?> UntilReadyAsync(TimeProvider time, DateTimeOffset deadline, Duration setupBudget, CancellationToken ct)
    {
        var ready = new Uri(new Uri(Url), _plan.Ready);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // No proxy: a loopback probe sent through HTTP_PROXY would judge the proxy. No timeout of
        // its own: the deadline below ends a request the server accepted and never answered.
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        try
        {
            var expired = WakeTimer.At(time, deadline, stop.Token);
            var answered = "it never answered";
            while (true)
            {
                var probe = ProbeAsync(client, ready, stop.Token);
                await Task.WhenAny(probe, Process.Exited, expired);
                ct.ThrowIfCancellationRequested();
                if (probe.IsCompletedSuccessfully && probe.Result.Ready) return null;
                if (Process.Exited.IsCompleted) return ExitedFirst();
                if (!probe.IsCompleted) return NotReady(setupBudget, $"GET {_plan.Ready} had not answered");
                answered = (await probe).Answer;

                var again = WakeTimer.At(time, Min(time.GetUtcNow() + _plan.ReadyEvery, deadline), stop.Token);
                await Task.WhenAny(again, Process.Exited, expired);
                ct.ThrowIfCancellationRequested();
                if (Process.Exited.IsCompleted) return ExitedFirst();
                if (expired.IsCompleted || time.GetUtcNow() >= deadline) return NotReady(setupBudget, $"GET {_plan.Ready} last {answered}");
            }
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    private CheckResult ExitedFirst() => new CheckResult.Fail([new Finding("serve",
        $"the server '{Command(_plan)}' (line {_plan.Line}) exited before it was ready, {Process.Cited()}",
        "run the server's command by hand with the env its serve block gives it; the output says why it stopped")]);

    private CheckResult NotReady(Duration setupBudget, string answer) => new CheckResult.Fail([new Finding("serve",
        $"the server '{Command(_plan)}' (line {_plan.Line}) was not ready within the setup budget of {setupBudget}: {answer}; {Process.Cited()}",
        $"make GET {_plan.Ready} answer 2xx once the server can serve, on the port {{app.port}} gives it")]);

    private sealed record Probe(bool Ready, string Answer);

    // One request; a refused or reset connection is an answer like any other, not a fault.
    private static async Task<Probe> ProbeAsync(HttpClient client, Uri ready, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(ready, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            return new Probe(status is >= 200 and < 300, $"answered {status.ToString(CultureInfo.InvariantCulture)}");
        }
        catch (HttpRequestException e)
        {
            return new Probe(false, $"failed: {e.Message}");
        }
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
