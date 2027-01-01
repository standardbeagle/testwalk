using System.Collections.Immutable;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Engine;

/// <summary>
/// <c>testwalk [--tier &lt;name&gt;,...] [--select &lt;item&gt;...]</c> runs the repository's tiers
/// (<see cref="TestRunner"/>); <c>testwalk reap</c> only tears down what dead runs left;
/// <c>testwalk init dotnet|ts</c> writes an adapter (<see cref="TestAdapters"/>). The
/// exit and the stdout JSON are a check's (<see cref="CheckExitCodes"/>); the runner's lines, usage
/// errors and reaps go to stderr, so stdout is the result alone.
/// </summary>
public static class TestCommand
{
    public const string Noun = "test";

    public const string Usage =
        "usage: testwalk [--tier <name>,...] [options] [--select <item>...]\n" +
        "       testwalk --reached [--base <ref>] [--tier <name>,...] [options]   (only the tests and models a change reaches; it says what it left out)\n" +
        "         options: --fail-fast  --no-schedule  --no-history  --resume  --base <ref>  --batch-target <duration>  --slots <n>  --events stdout|none\n" +
        "                  --notify beagleterm[=<to>]  --notify-command <shell command>\n" +
        "       testwalk fast [--staged] [--all] [--base <ref>] [--tier <name>,...] [options]   (the checks a change reaches)\n" +
        "       testwalk hook install|uninstall   (a git pre-commit hook running `testwalk fast --staged`)\n" +
        "       testwalk history [--tier <name>] [--json]\n" +
        "       testwalk stats [--json] [--since <ref|date>]   (the runs recorded here, per tier; with a ref, that commit against HEAD)\n" +
        "       testwalk stats --at <ref>...   (prints the commands that measure an older commit; it starts nothing)\n" +
        "       testwalk kills <folder> [--json]   (which test catches which fault, from reports of runs with and without one)\n" +
        "       testwalk driver dotnet|go|gtest|ctest|vitest|playwright|cargo   (serves the driver protocol on stdin/stdout)\n" +
        "       testwalk reap\n" +
        "       testwalk init dotnet|ts\n" +
        "       testwalk init models [dotnet|ts|go|cpp|rust|python|kw] [--name <entity>] [--seams]\n" +
        "       testwalk services up|status";

    /// <param name="tellTerminal">Begins the reports to the terminal, once there is a run; null tells no terminal.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, Func<string, string?> environment, string workingDirectory,
        TimeProvider time, ICpuPressure pressure, TextWriter stdout, TextWriter stderr, CancellationToken ct,
        Func<string, Notify.ProgramStatus>? tellTerminal = null)
    {
        var start = time.GetTimestamp();
        if (args.Count > 0 && args[0] == "driver")
        {
            if (args.Count != 2 || Drivers.Builtin.DriverHost.Find(args[1]) is not { } builtin)
                return await UsageAsync(stderr, $"driver takes one built-in driver: {string.Join(", ", Drivers.TierDriver.Builtins)}");
            return await Drivers.Builtin.DriverHost.ServeAsync(builtin, Console.In, stdout, stderr, ct);
        }
        if (args is ["--version"])
        {
            await stdout.WriteLineAsync($"testwalk {TestAdapters.Version}");
            return CheckExitCodes.Pass;
        }
        if (args is ["--help"] or ["-h"])
        {
            await stdout.WriteLineAsync(Usage);
            return CheckExitCodes.Pass;
        }
        if (args.Count > 0 && args[0] == "init" && args.Count >= 2 && args[1] == "models")
        {
            try
            {
                foreach (var line in Models.ModelsInit.Init(workingDirectory, [.. args.Skip(2)], docker: DockerCli.Find(environment("PATH")) is not null)) await stderr.WriteLineAsync($"testwalk: {line}");
            }
            catch (AdapterInitRefusedException e)
            {
                return await UsageAsync(stderr, e.Message);
            }
            return CheckExitCodes.Pass;
        }
        if (args.Count > 0 && args[0] == "init")
        {
            if (args.Count != 2) return await UsageAsync(stderr, $"init takes one platform: {string.Join(" or ", TestAdapters.All.Select(a => a.Platform))}");
            try
            {
                foreach (var line in TestAdapters.Init(workingDirectory, args[1], TestAdapters.Version)) await stderr.WriteLineAsync($"testwalk: {line}");
            }
            catch (AdapterInitRefusedException e)
            {
                return await UsageAsync(stderr, e.Message);
            }
            return CheckExitCodes.Pass;
        }
        if (args.Count > 0 && args[0] == "kills")
            return await Ranking.KillsCommand.RunAsync([.. args.Skip(1)], workingDirectory, stdout, stderr);

        // From here on a command needs the run's own files, or starts processes.
        if (HostTools.NoRunOn(HostTools.ThisSystem) is { } elsewhere)
        {
            await stdout.WriteLineAsync(CheckCli.Render(Noun, new CheckResult.Missing(elsewhere)));
            return CheckExitCodes.Missing;
        }

        // After the system: a hook that runs `testwalk fast` where no run starts would stop every commit.
        if (args.Count > 0 && args[0] == "hook")
            return await GitHook.RunAsync([.. args.Skip(1)], workingDirectory, stdout, stderr, ct);
        if (HostTools.Home(environment) is not { Length: > 0 } home)
            return await UsageAsync(stderr, "HOME is not set; the run's ledger lives under ~/.local/state/testwalk/test-runs");
        var ledgers = RunLedger.DirectoryUnder(home);
        var servicesFile = HostServicesFile.PathUnder(home);

        var fast = args.Count > 0 && args[0] == "fast";
        if (fast) args = [.. args.Skip(1)];
        if (args.Count > 0 && args[0] == "services")
            return await ServicesCommand.RunAsync([.. args.Skip(1)], environment, workingDirectory, home, stdout, stderr, ct);

        ImmutableArray<HostService> services;
        try
        {
            services = HostServicesFile.Read(servicesFile);
        }
        catch (HostServicesFileException e)
        {
            await stderr.WriteLineAsync($"testwalk: {e.Message}");
            return CheckExitCodes.Unreadable;
        }

        if (args.Count > 0 && args[0] == "reap")
        {
            if (args.Count != 1) return await UsageAsync(stderr, "reap takes no arguments");
            await using var ended = Notify.CheckReporter.For(environment, workingDirectory, stderr);
            return await ReapAsync(ledgers, services, time, stderr, ended, sweepRealms: true, ct) ? CheckExitCodes.Pass : CheckExitCodes.Unreadable;
        }
        if (args.Count > 0 && args[0] == "history")
            return await Scheduling.HistoryCommand.RunAsync([.. args.Skip(1)], workingDirectory, home, stdout, stderr, ct);

        if (args.Count > 0 && args[0] == "stats")
            return await Scheduling.StatsCommand.RunAsync([.. args.Skip(1)], workingDirectory, home, stdout, stderr, ct);

        string[]? tierNames = null;
        var selection = ImmutableArray<string>.Empty;
        var flags = new RunFlags();
        bool staged = false, all = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "--staged" or "--all")
            {
                if (!fast) return await UsageAsync(stderr, $"{args[i]} is `testwalk fast`'s");
                if (args[i] == "--staged") staged = true;
                else all = true;
                continue;
            }
            if (args[i] == "--select")
            {
                selection = [.. args.Skip(i + 1)];
                break;
            }
            if (flags.Take(args, ref i) is { } bad) return await UsageAsync(stderr, bad);
            if (flags.Took) continue;
            if (args[i] != "--tier") return await UsageAsync(stderr, $"unknown argument '{args[i]}'; use --tier <name>,..., the options in --help, and --select <item>...");
            if (tierNames is not null) return await UsageAsync(stderr, "--tier is given twice; name every tier in one comma-separated list");
            if (i + 1 >= args.Count || args[i + 1].Split(',') is not { } names || names.Any(n => n.Length == 0))
                return await UsageAsync(stderr, "--tier needs a comma-separated list of tier names");
            tierNames = names;
            i++;
        }
        if (flags.Reached)
        {
            var clash = fast ? "fast" : !selection.IsEmpty ? "--select" : !flags.Schedule ? "--no-schedule" : !flags.History ? "--no-history" : flags.Resume ? "--resume" : null;
            if (clash is not null) return await UsageAsync(stderr, $"--reached does not go with {clash}: it picks the tests itself, from the change and the history");
        }

        var file = ModuleMap.PathIn(workingDirectory);
        if (!File.Exists(file)) return await UsageAsync(stderr, $"there is no {ModuleMap.TestwalkFileName} in {workingDirectory}. "
            + "`testwalk init models` writes one with a first model and its driver; for the tests you have, it is one line: tier \"unit\" { driver \"go\" \"./...\" } "
            + $"(or {string.Join(", ", Drivers.TierDriver.Builtins.Where(b => b != "go"))})");
        TestPlan plan;
        try
        {
            plan = TestPlanFile.Read(await File.ReadAllTextAsync(file, ct), Path.GetDirectoryName(Path.GetFullPath(file)));
        }
        catch (TestPlanRefusedException e)
        {
            return await UsageAsync(stderr, e.In(Path.GetFileName(file)));
        }

        // The whole file's tiers: a run of some of them still knows which other tier drives a model.
        var declared = plan.Tiers;
        ImmutableArray<TestTier> tiers;
        if (tierNames is null)
            tiers = [.. plan.Tiers.Where(t => !t.NamedOnly)];
        else
        {
            if (tierNames.FirstOrDefault(n => plan.Tiers.All(t => t.Name != n)) is { } unknown)
                return await UsageAsync(stderr, $"--tier names '{unknown}', which {Path.GetFileName(file)} does not declare; its tiers are {string.Join(", ", plan.Tiers.Select(t => t.Name))}");
            tiers = [.. plan.Tiers.Where(t => tierNames.Contains(t.Name))];
        }
        // What `fast` picks from: null is every fast check, asked for with --all or because what changed cannot be told.
        ImmutableArray<string>? fastFiles = null;
        if (fast)
        {
            // Named-only tiers are in reach too: a models tier kept out of the default run still guards a commit.
            var candidates = tierNames is null ? plan.Tiers : tiers;
            var root = await Scheduling.ChangeContext.RootAsync(workingDirectory, ct) ?? workingDirectory;
            if (!all && staged)
                fastFiles = await Scheduling.ChangeContext.StagedFilesAsync(workingDirectory, ct);
            else if (!all)
            {
                var since = await Scheduling.ChangeContext.ChangeAsync(workingDirectory, flags.Base, ct);
                if (since.Untold is { } why) await stderr.WriteLineAsync($"testwalk fast: every fast check is in reach: what changed cannot be told: {why}");
                else fastFiles = since.Files;
            }
            tiers = FastMode.Select(candidates, root, workingDirectory, fastFiles);
            if (tiers.IsEmpty)
            {
                await stderr.WriteLineAsync(fastFiles is { } files
                    ? $"testwalk fast: the change ({files.Length} files) reaches no fast check"
                    : "testwalk fast: there is no fast check to run");
                await stdout.WriteLineAsync(CheckCli.Render(Noun, new CheckResult.Pass([])));
                return CheckExitCodes.Pass;
            }
            // The static checks need no build: a pre-commit run that built would never be cheap enough to keep.
            plan = plan with { Builds = [], Tiers = tiers };
            await stderr.WriteLineAsync($"testwalk fast: {string.Join(", ", tiers.Select(t => t.Models.IsEmpty ? t.Name : $"{t.Name} ({string.Join(", ", t.Models.Select(m => m.Id))})"))}");
        }
        if (tiers.IsEmpty) return await UsageAsync(stderr, "every tier is named-only; name the ones to run with --tier");
        // What can hold no selected test is left out here, so that nothing below starts or looks for what only it needs.
        var selected = TestSelection.Read(workingDirectory, selection);
        var unselected = tiers.Where(t => selected.RulesOut(t, workingDirectory)).ToImmutableArray();
        tiers = tiers.RemoveRange(unselected);
        foreach (var tier in unselected) await stderr.WriteLineAsync($"{tier.Name}  not run  {TestSelection.NoTest}");
        // Whether the others start anything may be for a driver to say, which the runner asks once the builds are done.
        var listsFirst = !selected.IsEmpty && tiers.Any(t => t.ListsBeforeServices);
        var change = flags.Reached || flags.Schedule && tiers.Any(t => t.Driver is not null)
            ? await Scheduling.ChangeContext.ChangeAsync(workingDirectory, flags.Base, ct)
            : null;
        Reach? reach = null;
        if (flags.Reached)
        {
            (tiers, reach) = ReachedMode.Select(plan, tiers, change!, workingDirectory, flags.Base);
            await stderr.WriteLineAsync($"testwalk --reached: {reach.Said(change!.Files.Length)}");
        }
        var status = tellTerminal?.Invoke("starting");
        var known = Models.KnownUndriven.None;
        try
        {
            if (tiers.Any(t => !t.Models.IsEmpty)) known = await Models.KnownUndriven.ReadAsync(workingDirectory, plan.KnownUndriven, flags.Base, ct);
        }
        catch (CheckUnreadableException e)
        {
            var unknown = new CheckResult.Unreadable($"whether {Models.KnownUndriven.Node} only got shorter cannot be told: {e.Message}");
            status?.Ended(unknown, stopped: false);
            await stdout.WriteLineAsync(CheckCli.Render(Noun, unknown));
            return CheckExitCodes.For(unknown);
        }
        // Before the builds: a host without a service the tiers need cannot run them, however long the builds take.
        // The lease it holds ends when this method is left, whichever way: the last run that lets go has the services it shares stopped.
        using var hostServices = new RunServices(plan, services, servicesFile, home, environment, stderr);
        if (!listsFirst && hostServices.Missing(tiers) is { } missing)
        {
            status?.Ended(missing, stopped: false);
            await stdout.WriteLineAsync(CheckCli.Render(Noun, missing));
            return CheckExitCodes.For(missing);
        }

        if (TestAdapters.Stale(workingDirectory) is { } stale) return await UsageAsync(stderr, stale);

        // Also before the builds: a service that does not start ends the run before they are paid for.
        if (!listsFirst && await hostServices.StartAsync(tiers, ct) is { } unready)
        {
            status?.Ended(unready, stopped: false);
            await stdout.WriteLineAsync(CheckCli.Render(Noun, unready));
            return CheckExitCodes.For(unready);
        }

        // Stale realms are swept only by a run that uses Keycloak, whose Keycloak is up by now: one that uses none
        // never asks the host's (which may be stopped, and then answers nothing).
        var checks = Notify.CheckReporter.For(environment, workingDirectory, stderr);
        await ReapAsync(ledgers, services, time, stderr, checks, sweepRealms: !listsFirst && UsesKeycloak(tiers), ct);
        var reports = Runs.EarlierNames.Read(environment, TestRun.ReportsVariable);
        // The admin passwords are the host's, not the run's, but no output of the run may carry them either.
        ImmutableArray<RunSecret> held = [.. services.Select(s => new RunSecret($"{s.Name} admin password", s.AdminPassword))];
        // Before the first build: what the run measures is the tree as it is now. Three questions to git that need nothing of each other.
        var recorded = flags.History || reports is not null;
        var (asksKey, asksCheckedOut, asksBase) = (Scheduling.ChangeContext.RepositoryKeyAsync(workingDirectory, ct),
            recorded ? Scheduling.ChangeContext.CheckedOutAsync(workingDirectory, ct) : Task.FromResult<(string?, bool?)>((null, null)),
            recorded ? BaseAsync() : Task.FromResult<string?>(null));
        await Task.WhenAll(asksKey, asksCheckedOut, asksBase);
        var key = await asksKey;
        var options = RunOptions.Default with
        {
            Schedule = flags.Schedule,
            FailFast = flags.FailFast || plan.FailFast,
            BatchTarget = flags.BatchTarget,
            Slots = flags.Slots,
            ChangedFiles = change?.Files ?? [],
            Reach = reach,
            Modules = plan.Modules,
            HistoryPath = flags.History ? Scheduling.TestHistory.FileFor(Scheduling.TestHistory.DirectoryUnder(home), key) : null,
        };
        if (recorded)
        {
            var (commit, dirty) = await asksCheckedOut;
            options = options with
            {
                Asked = new(new(fast ? Scheduling.RunSelection.Fast : flags.Reached ? Scheduling.RunSelection.Reached : Scheduling.RunSelection.Run,
                        tierNames is null ? null : [.. tierNames], selection.Length),
                    commit, commit is null ? null : await asksBase, dirty, reach?.NotRun ?? NotRun(),
                    flags.History ? Scheduling.RunHistory.FileFor(Scheduling.TestHistory.DirectoryUnder(home), key) : null),
            };
        }
        var notifier = Notify.Notifiers.For(flags, plan, environment, workingDirectory, stdout, stderr);
        // A run of a part keeps no notes: they would clear those of a full run that was cut short.
        await using var kept = flags.History && !fast && reach is null && tiers.Any(t => t.Driver is not null)
            ? await OpenKeptAsync(home, workingDirectory, tierNames is null ? [] : tiers.Select(t => t.Name), selection,
                flags.Resume || environment("TESTWALK_RESUME") == "1" || environment(Batching.RoomFile.RestartVariable) is { Length: > 0 }, environment, stderr, ct)
            : null;
        options = options with { Kept = kept, Status = status };
        var result = await new TestRunner(time, stderr, pressure).RunAsync(
            new TestRunRequest(plan, tiers, selection, workingDirectory, ledgers, reports, held, services, BrowsersPath: BrowserStore.StoreUnder(home))
            {
                Options = options,
                Started = start,
                Notifier = notifier,
                Tman = Batching.TmanCli.Find(environment, workingDirectory),
                Environment = environment,
                Checks = checks,
                Services = hostServices,
                ReadyServices = listsFirst ? ReadyAsync : null,
                Duty = new Models.ModelDuty(declared, known, workingDirectory),
            }, ct);
        status?.Ended(result, stopped: false);     // the runner told it already, unless it never began
        await stdout.WriteLineAsync(CheckCli.Render(Noun, result));
        return CheckExitCodes.For(result);

        bool UsesKeycloak(ImmutableArray<TestTier> chosen) => ServiceSetup.Needed(plan, chosen).Contains(TestService.Keycloak);

        async Task<CheckResult?> ReadyAsync(ImmutableArray<TestTier> chosen, CancellationToken stop)
        {
            if (hostServices.Missing(chosen) is { } lacking) return lacking;
            if (await hostServices.StartAsync(chosen, stop) is { } unstarted) return unstarted;
            if (UsesKeycloak(chosen)) await SweepRealmsAsync(ledgers, services, time, stderr, stop);
            return null;
        }

        async Task<string?> BaseAsync()
        {
            try
            {
                return await Scheduling.ChangeContext.BaseCommitAsync(workingDirectory, flags.Base, ct);
            }
            catch (CheckUnreadableException)
            {
                return null;     // a shallow clone, or a --base that is no commit
            }
        }

        ImmutableArray<TierNotRun> NotRun() =>
        [
            .. declared.Where(t => tiers.All(ran => ran.Name != t.Name)).Select(t =>
                unselected.Contains(t) ? TierNotRun.Of(t, TestSelection.NoTest)
                : !fast || tierNames?.Contains(t.Name) == false ? TierNotRun.NotNamed(t)
                : TierNotRun.Of(t, fastFiles is null ? "it has no fast check" : "the change reaches no fast check of it")),
        ];
    }

    // The notes of this run's inputs, or null where nothing can be kept, which is a line and never a reason to fail the run.
    private static async Task<Scheduling.KeptResults?> OpenKeptAsync(string home, string repo, IEnumerable<string> tiers, ImmutableArray<string> selection,
        bool resume, Func<string, string?> environment, TextWriter stderr, CancellationToken ct)
    {
        var tree = await Scheduling.RunInputs.TreeAsync(repo, ct);
        if (tree is null)
        {
            if (resume) await stderr.WriteLineAsync("testwalk: nothing to go on from: what is in this tree cannot be told (no git, a changed submodule, an open merge, or too much changed)");
            return null;
        }
        var directory = Scheduling.KeptResults.DirectoryUnder(home);
        try
        {
            Scheduling.KeptResults.Prune(directory, TimeProvider.System.GetUtcNow());
            var key = Scheduling.RunInputs.Key(tree, repo, tiers, selection, environment);
            var kept = Scheduling.KeptResults.Open(Path.Combine(directory, key + ".jsonl"), Ulid.NewUlid().ToString().ToLowerInvariant(), resume, tree,
                token => Scheduling.RunInputs.TreeAsync(repo, token));
            if (resume)
                await stderr.WriteLineAsync(kept is null ? "testwalk: another run of the same inputs is going on; this one runs everything"
                    : kept.Kept.IsEmpty ? "testwalk: no run of the same inputs was cut short; this one runs everything"
                    : $"testwalk: going on from a run that was cut short: {kept.Kept.Length} tests had passed");
            return kept;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"testwalk: passed tests are not kept for a next run: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Reaps every dead run's ledger, a line each; false when a ledger could not be read or something survived. A stop does not wait for a
    /// service that is asked to drop something: a ledger is deleted only once nothing it names is left, so the next reap finds the rest.
    /// </summary>
    private static async Task<bool> ReapAsync(string ledgers, ImmutableArray<HostService> services, TimeProvider time, TextWriter stderr,
        Notify.CheckReporter checks, bool sweepRealms, CancellationToken ct)
    {
        var clean = true;
        foreach (var reaped in (await LedgerReaper.ReapDeadAsync(ledgers, services).WaitAsync(ct)).AddRange(await LedgerReaper.ReapDeadAsync(EarlierLedgers(ledgers), services).WaitAsync(ct)))
        {
            var open = reaped.Checks.Length;
            foreach (var check in reaped.Checks)
                checks.Abandoned(check, () =>
                {
                    // Told one after another, so no two of these run at once.
                    if (--open == 0) LedgerReaper.ChecksEnded(reaped);
                });
            if (reaped.OnlyChecks) continue;
            if (reaped.Unreadable is { } why)
            {
                clean = false;
                await stderr.WriteLineAsync($"testwalk: kept {reaped.Ledger}: {why}");
            }
            else if (!reaped.Survivors.IsEmpty)
            {
                clean = false;
                await stderr.WriteLineAsync($"testwalk: run {reaped.Run} was torn down but these survived, so its ledger is kept: "
                    + string.Join(", ", reaped.Survivors.Select(s => s.What)));
            }
            else
                await stderr.WriteLineAsync($"testwalk: reaped run {reaped.Run}, whose runner is gone");
        }
        return sweepRealms ? await SweepRealmsAsync(ledgers, services, time, stderr, ct) && clean : clean;
    }

    /// <summary>Removes the run realms no ledger names and that are over a day old, a line each; false when one could not be.</summary>
    private static async Task<bool> SweepRealmsAsync(string ledgers, ImmutableArray<HostService> services, TimeProvider time, TextWriter stderr, CancellationToken ct)
    {
        var clean = true;
        foreach (var realm in await RunRealmSweep.SweepAsync(ledgers, services, time.GetUtcNow(), ct, earlierLedgers: EarlierLedgers(ledgers)))
        {
            if (realm.Failure is { } why && realm.Realm == "*")
            {
                clean = false;
                await stderr.WriteLineAsync($"testwalk: could not reach Keycloak on {HostService.Host}:{realm.Port} to sweep stale run realms ({why}); "
                    + $"`{ServicesCommand.UpCommand}` starts it, and the next sweep removes them");
            }
            else if (realm.Failure is { } failed)
            {
                clean = false;
                await stderr.WriteLineAsync($"testwalk: could not sweep run realm {realm.Realm} on {HostService.Host}:{realm.Port}: {failed}");
            }
            else
                await stderr.WriteLineAsync($"testwalk: removed realm {realm.Realm} on {HostService.Host}:{realm.Port}, whose run no ledger names and started over a day ago");
        }
        return clean;
    }

    // The ledgers' directory under testwalk's earlier name, beside ledgers: ~/.local/state/<name>/test-runs.
    private static string EarlierLedgers(string ledgers) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ledgers)!)!, Runs.EarlierNames.EarlierDirectory, Path.GetFileName(ledgers));

    private static async Task<int> UsageAsync(TextWriter stderr, string message)
    {
        await stderr.WriteLineAsync($"testwalk: {message}");
        return CheckExitCodes.Usage;
    }
}
