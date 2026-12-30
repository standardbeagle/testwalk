using System.Collections.Immutable;
using System.Reflection;
using Testwalk.Reports;

namespace Testwalk.Engine;

/// <summary>
/// What testwalk adds to a run beyond the plan: whether to order driver tiers failure-first
/// (<see cref="Schedule"/>), whether the first failure ends a driver tier's run (<see cref="FailFast"/>), the
/// files the change touched and the module map that relates them to tests, where the history is kept, and how
/// testwalk starts itself as a built-in driver (<see cref="SelfCommand"/>).
/// </summary>
public sealed record RunOptions(bool Schedule, bool FailFast, ImmutableArray<string> ChangedFiles, ModuleMap Modules, string? HistoryPath)
{
    public static RunOptions Default { get; } = new(true, false, [], ModuleMap.Empty, null);

    /// <summary>The argv that runs this testwalk, before <c>driver &lt;name&gt;</c>.</summary>
    public ImmutableArray<string> SelfCommand { get; init; } = DetectSelf();

    /// <summary>The duration a driver tier's batches aim at (<c>--batch-target</c>), over every tier's own; null for each tier's.</summary>
    public TimeSpan? BatchTarget { get; init; }

    /// <summary>How many batches run at once (<c>--slots</c>), over every tier's own; null for each tier's, else half the cores.</summary>
    public int? Slots { get; init; }

    /// <summary>Where this run notes each test that passes, and what it goes on from (<c>--resume</c>); null notes nothing.</summary>
    public Scheduling.KeptResults? Kept { get; init; }

    /// <summary>What <c>--reached</c> keeps the run to; null runs every test of its tiers.</summary>
    public Reach? Reach { get; init; }

    /// <summary>Where the run tells its terminal how far it is; null tells none.</summary>
    public Notify.ProgramStatus? Status { get; init; }

    /// <summary>What the run's record says of the command line and the tree (<see cref="Scheduling.RunHistory"/>); null makes no record.</summary>
    public Scheduling.RunAsked? Asked { get; init; }

    /// <summary>The command that runs one test of a tier alone.</summary>
    public ImmutableArray<string> ReproFor(string tier, string test) => ["testwalk", "--tier", tier, "--select", test];

    /// <summary>
    /// This process when it is testwalk (the installed tool's apphost, or <c>dotnet testwalk.dll</c>); else the
    /// testwalk.dll beside this library, run by dotnet; else <c>testwalk</c> on PATH.
    /// </summary>
    public static ImmutableArray<string> DetectSelf()
    {
        var process = Environment.ProcessPath;
        if (process is not null && Path.GetFileNameWithoutExtension(process) == "testwalk") return [process];
        var entry = Assembly.GetEntryAssembly();
        if (entry?.GetName().Name == "testwalk" && process is not null) return [process, entry.Location];
        var beside = Path.Combine(Path.GetDirectoryName(typeof(RunOptions).Assembly.Location) ?? "", "testwalk.dll");
        if (File.Exists(beside)) return ["dotnet", beside];
        return ["testwalk"];
    }
}
