using System.Runtime.InteropServices;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// The warm server end to end: <c>worktrack test</c> starting a real HTTP server (a raw-socket
/// Python script, which starts in a few milliseconds), probing it, sharing it between tiers and
/// stopping it. Readiness is a real process starting to listen, so these run on the real clock;
/// a test that needs the setup budget to pass shifts the clock it hands the runner, never sleeps.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class WarmServerTests
{
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    internal static extern int MakeFifo(string path, uint mode);

    /// <summary>
    /// <c>python3 serve.py &lt;port&gt;</c>, by <c>SERVE_MODE</c>: <c>ok</c> answers 200 to every
    /// request; <c>exit</c> prints and exits 3 before listening; <c>warming</c> answers 503, telling
    /// <c>warming.fifo</c> after the first; <c>stubborn</c> answers 200 and ignores SIGTERM. Each
    /// writes its pid to <c>server-pid.txt</c> and its request lines to <c>server-requests.txt</c>.
    /// </summary>
    private const string Server = """
        import os, signal, socket, sys
        port, mode = int(sys.argv[1]), os.environ["SERVE_MODE"]
        with open("server-pid.txt", "w") as f: f.write(str(os.getpid()))
        if mode == "exit":
            print("no config at /etc/app.toml", flush=True)
            sys.exit(3)
        if mode == "stubborn":
            signal.signal(signal.SIGTERM, signal.SIG_IGN)
        s = socket.socket()
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.bind(("127.0.0.1", port))
        s.listen(64)
        print("listening on", port, flush=True)
        status, told = (b"503 Service Unavailable" if mode == "warming" else b"200 OK"), False
        while True:
            c, _ = s.accept()
            line = c.recv(65536).split(b"\r\n", 1)[0]
            with open("server-requests.txt", "ab") as f: f.write(line + b"\n")
            c.sendall(b"HTTP/1.1 " + status + b"\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok")
            c.close()
            if mode == "warming" and not told:
                told = True
                with open("warming.fifo", "w") as f: f.write("503\n")
        """;

    internal static string Plan(string mode, string tiers, string stopGrace = "5s") => $$"""
        setup-budget "30s"
        serve "python3" "-I" "-S" "serve.py" "{app.port}" {
          ready "/health"
          ready-every "5ms"
          stop-grace "{{stopGrace}}"
          env "SERVE_MODE" "{{mode}}"
          env "SERVE_URL" "{app.url}"
        }

        """ + tiers;

    internal static readonly string NeedsServe = "  needs \"serve\"\n";

    internal static RunnerGround Ground(string mode, string tiers, string stopGrace = "5s")
    {
        var ground = RunnerGround.Create(Plan(mode, tiers, stopGrace));
        ground.Write("serve.py", Server);
        return ground;
    }

    internal static int ServerPid(RunnerGround ground) =>
        int.Parse(ground.Read("server-pid.txt").Trim(), System.Globalization.CultureInfo.InvariantCulture);

    // Two tiers share one server; the tier before them and the one after see none, and it is gone by then.
    [Fact]
    public async Task One_server_starts_before_the_first_tier_that_needs_it_and_stops_after_the_last()
    {
        using var ground = Ground("ok",
            RunnerGround.Tier("unit") + RunnerGround.Tier("api", NeedsServe) + RunnerGround.Tier("e2e", NeedsServe) + RunnerGround.Tier("lint"));
        foreach (var tier in new[] { "unit", "api", "e2e", "lint" }) ground.Cases(tier, $"{tier}1 passed 0.01");
        const string seen = "if kill -0 \"$(cat server-pid.txt)\" 2>/dev/null; then echo up; else echo down; fi > \"server-$WORKTRACK_TEST_TIER.txt\"\n";
        foreach (var tier in new[] { "api", "e2e", "lint" }) ground.Write($"then-{tier}.sh", seen);

        var output = await ground.Run(TimeProvider.System);

        Assert.True(output.Exit == 0, output.ToString());
        var (api, e2e) = (ground.EnvContract("api"), ground.EnvContract("e2e"));
        Assert.Matches("^http://127\\.0\\.0\\.1:[0-9]+$", api[WarmServerUrl]);
        Assert.Equal(api[WarmServerUrl], e2e[WarmServerUrl]);
        Assert.False(ground.EnvContract("unit").ContainsKey(WarmServerUrl));
        Assert.False(ground.EnvContract("lint").ContainsKey(WarmServerUrl));
        Assert.Equal(["up", "up", "down"], new[] { "api", "e2e", "lint" }.Select(t => ground.Read($"server-{t}.txt").Trim()));
        Assert.Contains("GET /health HTTP/1.1", ground.Read("server-requests.txt"));
        Assert.Single(output.Stderr.Split('\n'), l => l.StartsWith("serve  python3", StringComparison.Ordinal));
        Assert.Contains($"ready {api[WarmServerUrl]}", output.Stderr);
        Assert.Contains("serve  stopped", output.Stderr);
        Assert.True(RunnerGround.Ended(ServerPid(ground)));
    }

    private const string WarmServerUrl = Testwalk.Engine.WarmServer.AppUrlVariable;

    [Fact]
    public async Task A_server_that_exits_before_it_is_ready_fails_the_run_quoting_its_output()
    {
        using var ground = Ground("exit", RunnerGround.Tier("api", NeedsServe));
        ground.Cases("api", "a passed 0.01");

        var output = await ground.Run(TimeProvider.System);

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        var message = Assert.Single(output.Messages());
        Assert.Contains("the server 'python3 -I -S serve.py {app.port}' (line 2) exited before it was ready, exit 3: no config at /etc/app.toml", message);
        Assert.False(ground.Exists("argv-api.txt"), "a tier ran without its server");
    }

    // The server listens but answers 503; once it has answered, the test moves the runner's clock past
    // the setup budget, and the next back-off sees the deadline gone.
    [Fact]
    public async Task A_server_not_ready_within_the_setup_budget_fails_the_run_naming_its_last_answer()
    {
        using var ground = Ground("warming", RunnerGround.Tier("api", NeedsServe));
        Assert.Equal(0, MakeFifo(Path.Combine(ground.Repo, "warming.fifo"), Convert.ToUInt32("600", 8)));
        var clock = new ShiftedClock();
        var answered = Task.Run(() => File.ReadAllText(Path.Combine(ground.Repo, "warming.fifo")));

        var run = ground.Run(clock);
        if (await Task.WhenAny(answered, run) == run)
        {
            await File.WriteAllTextAsync(Path.Combine(ground.Repo, "warming.fifo"), "", CancellationToken.None);
            Assert.Fail($"the run ended before the server answered:\n{await run}");
        }
        clock.Shift(TimeSpan.FromMinutes(1));
        var output = await run;

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        var message = Assert.Single(output.Messages());
        Assert.Contains("was not ready within the setup budget of 30s: GET /health last answered 503", message);
        Assert.Contains("still running: listening on", message);
        Assert.True(RunnerGround.Ended(ServerPid(ground)), "a server that never became ready was left running");
        Assert.False(ground.Exists("argv-api.txt"));
    }

    [Fact]
    public async Task A_server_that_ignores_SIGTERM_is_killed_after_its_stop_grace()
    {
        using var ground = Ground("stubborn", RunnerGround.Tier("api", NeedsServe), stopGrace: "20ms");
        ground.Cases("api", "a passed 0.01");

        var output = await ground.Run(TimeProvider.System);

        Assert.True(output.Exit == 0, output.ToString());
        Assert.Contains("serve  killed after its stop-grace", output.Stderr);
        Assert.True(RunnerGround.Ended(ServerPid(ground)));
    }

    [Fact]
    public async Task A_server_that_dies_during_a_tier_fails_the_run_and_ends_the_tiers()
    {
        using var ground = Ground("ok", RunnerGround.Tier("api", NeedsServe) + RunnerGround.Tier("e2e", NeedsServe));
        ground.Cases("api", "a passed 0.01");
        ground.Write("then-api.sh", "kill -9 \"$(cat server-pid.txt)\"\nwhile kill -0 \"$(cat server-pid.txt)\" 2>/dev/null; do :; done\n");

        var output = await ground.Run(TimeProvider.System);

        Assert.Equal(CheckExitCodes.Fail, output.Exit);
        Assert.Contains("the server exited during tier 'api', exit 137", Assert.Single(output.Messages()));
        Assert.False(ground.Exists("argv-e2e.txt"));
    }

    /// <summary>The host's clock, moved on by whatever the test shifts it: its timers are the host's.</summary>
    private sealed class ShiftedClock : TimeProvider
    {
        private long _shift;

        public void Shift(TimeSpan by) => Interlocked.Add(ref _shift, by.Ticks);

        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _shift));
    }
}
