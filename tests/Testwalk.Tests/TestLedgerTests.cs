using System.Diagnostics;
using Testwalk.Reports;
using Testwalk.Runs;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>The reap of ledgers, in this process: what a reap keeps, and what it never touches.</summary>
[Trait("Tier", "Integration")]
public sealed class TestLedgerTests
{
    // A resource a later build records is not torn down by a build that cannot name it.
    [Fact]
    public async Task A_ledger_naming_a_kind_this_build_does_not_know_is_kept_and_named()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        Directory.CreateDirectory(ground.Ledgers);
        var ledger = Path.Combine(ground.Ledgers, "01future.json");
        File.WriteAllText(ledger, """{"run":"01future","runner":{"pid":1,"startTime":0},"repo":"/r","resources":[{"kind":"bucket","name":"wtt_x"}]}""");

        var reap = await ground.Run("reap");

        Assert.Equal(CheckExitCodes.Unreadable, reap.Exit);
        Assert.Contains($"kept {ledger}: the ledger is not one this build reads", reap.Stderr);
        Assert.True(File.Exists(ledger));
    }

    // A dead run's database on a service the host's file no longer names cannot be dropped: the
    // ledger is kept, naming it, rather than deleted as if it were gone.
    [Fact]
    public async Task A_dead_run_s_database_on_an_unknown_service_is_kept_and_named()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        Directory.CreateDirectory(ground.Ledgers);
        var ledger = Path.Combine(ground.Ledgers, "01gone.json");
        File.WriteAllText(ledger, """{"run":"01gone","runner":{"pid":1,"startTime":0},"repo":"/r","resources":[{"kind":"database","name":"wtt_01gone","port":1}]}""");

        var reap = await ground.Run("reap");

        Assert.Equal(CheckExitCodes.Unreadable, reap.Exit);
        Assert.Contains("database wtt_01gone on 127.0.0.1:1 (this host's services file names no postgres on that port", reap.Stderr);
        Assert.True(File.Exists(ledger));
    }

    // A dead run's directory holding what this user cannot remove (a container wrote it as root) is a survivor:
    // the reap names it and keeps the ledger, and does not throw, which ended every later run on the host.
    [Fact]
    public async Task A_dead_run_s_directory_that_cannot_be_removed_is_kept_and_named()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;   // root removes it anyway
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        Directory.CreateDirectory(ground.Ledgers);
        var made = Path.Combine(ground.Root, "made");
        var locked = Path.Combine(made, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "state"), "x");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var ledger = Path.Combine(ground.Ledgers, "01locked.json");
            File.WriteAllText(ledger, $$"""{"run":"01locked","runner":{"pid":1,"startTime":0},"repo":"/r","resources":[{"kind":"directory","path":"{{made}}"}]}""");

            var reap = await ground.Run("reap");

            Assert.Equal(CheckExitCodes.Unreadable, reap.Exit);
            Assert.Contains($"directory {made} (", reap.Stderr);
            Assert.True(File.Exists(ledger));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // A reap never touches a run in progress: its runner is this process.
    [Fact]
    public async Task A_live_runner_s_ledger_is_left_alone()
    {
        using var ground = RunnerGround.Create(RunnerGround.Tier("unit"));
        var made = Path.Combine(ground.Root, "made");
        var live = Testwalk.Engine.RunLedger.Open(ground.Ledgers, "01live", ground.Repo);
        live.Add(new Testwalk.Engine.LedgerDirectory(made));
        Directory.CreateDirectory(made);

        var reap = await ground.Run("reap");

        Assert.True(reap.Exit == 0, reap.ToString());
        Assert.Equal("", reap.Stderr);
        Assert.True(Directory.Exists(made));
        Assert.Single(Directory.GetFiles(ground.Ledgers));
    }

    // A recorded leader's pid, once free, can be the id of a stranger's group: a daemon's session
    // whose leader forked and exited. A reap of a dead run must not kill that group.
    [Fact]
    public async Task A_reap_never_kills_a_stranger_s_group_led_once_by_a_recorded_pid()
    {
        // setsid makes sh the leader of a new group; sh leaves sleep in it and exits.
        using var shell = Process.Start(new ProcessStartInfo("setsid", ["sh", "-c", "sleep 30 >/dev/null 2>&1 & echo $!"]) { RedirectStandardOutput = true })!;
        var stranger = int.Parse((await shell.StandardOutput.ReadToEndAsync()).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        await shell.WaitForExitAsync();
        try
        {
            Assert.Equal(shell.Id, ProcFs.Stat(stranger)!.ProcessGroup);
            var self = RunProcesses.Host.Find(Environment.ProcessId)!;
            // A dead runner that once had the leader's pid: started before it, at another start time.
            var record = new LedgerRecord("01stranger", new LedgerRunner(1, self.StartTime), "/r", [new LedgerProcess(shell.Id, StartTime: self.StartTime)]);

            var survivors = await LedgerTeardown.TearDownAsync(record, []);

            Assert.True(ProcFs.Stat(stranger) is { HasEnded: false } && !ProcFs.KillPending(stranger), "the reap killed a group the run never made");
            // Nor can it tell that group is not the run's: it keeps the ledger, naming the group.
            Assert.Contains(survivors, s => s.What.StartsWith($"process group {shell.Id} ", StringComparison.Ordinal));
        }
        finally
        {
            ProcFs.Signal(stranger, ProcFs.SigKill);
        }
    }

    // A process killed by the teardown dies while the teardown looks at it: it is no survivor at any point of that.
    [Fact]
    public async Task A_process_the_teardown_killed_is_never_a_survivor()
    {
        var self = RunProcesses.Host.Find(Environment.ProcessId)!;
        for (var round = 0; round < 40; round++)
        {
            var run = $"01dying{round}";
            var start = new ProcessStartInfo("setsid", ["sh", "-c", "for i in $(seq 40); do sleep 1000 >/dev/null 2>&1 & done"]) { RedirectStandardOutput = true };
            start.Environment[RunLedger.RunVariable] = run;
            using var shell = Process.Start(start)!;
            await shell.WaitForExitAsync();
            var record = new LedgerRecord(run, new LedgerRunner(1, self.StartTime), "/r", [new LedgerProcess(shell.Id, StartTime: self.StartTime)]);

            Assert.Empty(await LedgerTeardown.TearDownAsync(record, []));
        }
    }

    // A test may start a process with an environment of its own, dropping the run's mark; it is
    // still in the run's group, which a member that does carry the mark proves the run's.
    [Fact]
    public async Task A_reap_kills_a_dead_run_s_group_member_that_lost_the_run_s_mark()
    {
        var start = new ProcessStartInfo("setsid", ["sh", "-c",
            $"sleep 1000 >/dev/null 2>&1 & echo $!; env -u {RunLedger.RunVariable} sleep 1000 >/dev/null 2>&1 & echo $!"]) { RedirectStandardOutput = true };
        start.Environment[RunLedger.RunVariable] = "01marked";
        using var shell = Process.Start(start)!;
        var members = (await shell.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => int.Parse(line, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        await shell.WaitForExitAsync();
        try
        {
            var self = RunProcesses.Host.Find(Environment.ProcessId)!;
            var record = new LedgerRecord("01marked", new LedgerRunner(1, self.StartTime), "/r", [new LedgerProcess(shell.Id, StartTime: self.StartTime)]);

            var survivors = await LedgerTeardown.TearDownAsync(record, []);

            Assert.Empty(survivors);
            Assert.All(members, pid => Assert.True(RunnerGround.Ended(pid), $"the run's process {pid} outlived the reap"));
        }
        finally
        {
            foreach (var pid in members) ProcFs.Signal(pid, ProcFs.SigKill);
        }
    }

    // A container that ran as root can leave a file in the run's directory the runner cannot delete. The reap
    // keeps the ledger and names the directory; it never throws, so the next run is not stopped by it.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task A_reap_keeps_the_ledger_of_a_directory_it_cannot_delete_and_does_not_throw()
    {
        var root = Directory.CreateTempSubdirectory("testwalk-undeletable-");
        var locked = Path.Combine(root.FullName, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "states.st"), "");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var self = RunProcesses.Host.Find(Environment.ProcessId)!;
            var record = new LedgerRecord("01locked", new LedgerRunner(1, self.StartTime), "/r", [new LedgerDirectory(root.FullName)]);

            var survivors = await LedgerTeardown.TearDownAsync(record, []);

            Assert.Contains(survivors, s => s.What.StartsWith($"directory {root.FullName} ", StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            root.Delete(recursive: true);
        }
    }
}
