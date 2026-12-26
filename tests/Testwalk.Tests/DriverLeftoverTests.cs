using System.Diagnostics;
using Testwalk.Runs;

namespace Testwalk.Tests;

/// <summary>What a driver leaves running when it ends: never waited for, and gone by the time its room is somebody else's.</summary>
[Trait("Tier", "Integration")]
public sealed class DriverLeftoverTests
{
    // `orphan`: its first run request starts a sleep in a session of its own, whose parent ends at once, and which holds the
    // driver's stderr. `crash`: its first run request starts a sleep in the driver's own group and dies. Every later run
    // request notes whether that sleep still runs (2 s are given to the kill).
    private const string Driver = """
        import json, os, subprocess, sys, time
        def send(o):
            sys.stdout.write(json.dumps(o) + "\n"); sys.stdout.flush()
        def runs(pid):
            try: return open("/proc/%s/stat" % pid).read().rsplit(")", 1)[1].split()[0] not in "ZX"
            except OSError: return False
        for line in sys.stdin:
            req = json.loads(line)
            op, rid = req["op"], req["id"]
            if op == "hello":
                send({"id": rid, "op": "hello", "driver": "fake", "version": "1", "protocol": 1, "capabilities": ["list", "run"] + PARALLEL})
            elif op == "list":
                send({"id": rid, "op": "list", "tests": [{"id": "a", "group": "a"}, {"id": "b", "group": "b"}]})
            elif op == "run":
                if os.path.exists("orphan"):
                    nap = open("orphan").read(); os.remove("orphan")
                    subprocess.run(["sh", "-c", "setsid sleep " + nap + " &"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
                    open("started", "w").close()
                if os.path.exists("crash"):
                    nap = open("crash").read(); os.remove("crash")
                    child = subprocess.Popen(["sleep", nap], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                    with open("left", "w") as f: f.write(str(child.pid))
                    os._exit(3)
                if os.path.exists("left"):
                    pid, end = open("left").read(), time.time() + 2
                    while runs(pid) and time.time() < end: time.sleep(0.02)
                    with open("seen", "a") as f: f.write("running\n" if runs(pid) else "gone\n")
                for i in req["ids"]: send({"id": rid, "op": "event", "test": i, "outcome": "pass", "seconds": 0.01})
                send({"id": rid, "op": "done", "exitCode": 0})
            elif op == "bye":
                break
        """;

    // Longer than any of these runs may take, and its own word to look for.
    private static string Nap() => $"120.{Random.Shared.Next(100_000_000, 1_000_000_000)}";

    private static RunnerGround Ground(bool parallel, string what, string nap)
    {
        var ground = RunnerGround.Create("tier \"unit\" {\n  driver-command \"python3\" \"driver.py\"\n}\n");
        ground.Write("driver.py", Driver.Replace("PARALLEL", parallel ? "[\"parallel\"]" : "[]"));
        ground.Write(what, nap);
        return ground;
    }

    private static int[] Living(string word) => [.. ProcFs.Pids().Where(pid =>
    {
        try { return File.ReadAllText($"/proc/{pid}/cmdline").Contains(word, StringComparison.Ordinal) && ProcFs.Stat(pid) is { HasEnded: false }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    })];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_orphan_that_holds_the_driver_s_stderr_does_not_hold_up_the_run_and_ends_with_it(bool parallel)
    {
        var nap = Nap();
        using var ground = Ground(parallel, "orphan", nap);
        var since = Stopwatch.StartNew();

        var output = await ground.Run("--slots", "1");

        Assert.True(output.Exit == 0, output.ToString());
        Assert.True(File.Exists(Path.Combine(ground.Repo, "started")));
        Assert.True(since.Elapsed < TimeSpan.FromSeconds(60), $"the run took {since.Elapsed.TotalSeconds:0} s: it waited for the orphan");
        Assert.Empty(Living(nap));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_crashed_driver_left_in_its_group_is_gone_before_the_next_piece_runs(bool parallel)
    {
        using var ground = Ground(parallel, "crash", Nap());

        var output = await ground.Run("--slots", "1");

        Assert.True(output.Exit == 0, output.ToString());
        var seen = ground.Read("seen").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(seen);
        Assert.All(seen, word => Assert.Equal("gone", word));
    }
}
