namespace Testwalk.Engine;

/// <summary>The command line's run options, before <c>--select</c> (which takes the rest of the line).</summary>
public sealed class RunFlags
{
    public bool FailFast { get; private set; }

    public bool Schedule { get; private set; } = true;

    public bool History { get; private set; } = true;

    /// <summary>Go on from a run of the same inputs that was cut short (<c>--resume</c>, <c>TESTWALK_RESUME=1</c>, or a scheduler's <c>TMAN_RESTART</c>).</summary>
    public bool Resume { get; private set; }

    /// <summary>Run only what the change reaches (<c>--reached</c>, <see cref="ReachedMode"/>).</summary>
    public bool Reached { get; private set; }

    public string? Base { get; private set; }

    /// <summary>How many batches run at once (<c>--slots 4</c>), over each tier's own.</summary>
    public int? Slots { get; private set; }

    /// <summary>The duration every driver tier's batches aim at (<c>--batch-target 20s</c>), over each tier's own.</summary>
    public TimeSpan? BatchTarget { get; private set; }

    /// <summary>Where the event lines go: <c>stdout</c> (the default) or <c>none</c>.</summary>
    public string Events { get; private set; } = "stdout";

    /// <summary>Set by <c>--notify beagleterm</c>; the value after <c>=</c>, if any, is the process to message.</summary>
    public bool BeagleTerm { get; private set; }

    public string? BeagleTermTo { get; private set; }

    public List<string> Commands { get; } = [];

    /// <summary>Whether the last <see cref="Take"/> consumed its argument.</summary>
    public bool Took { get; private set; }

    /// <summary>Consumes <c>args[i]</c> (and its value) when it is a run option; returns a usage message when it is one used wrongly.</summary>
    public string? Take(IReadOnlyList<string> args, ref int i)
    {
        Took = true;
        string? Value(ref int at)
        {
            if (at + 1 >= args.Count) return null;
            return args[++at];
        }
        switch (args[i])
        {
            case "--fail-fast": FailFast = true; return null;
            case "--no-schedule": Schedule = false; return null;
            case "--no-history": History = false; return null;
            case "--resume": Resume = true; return null;
            case "--reached": Reached = true; return null;
            case "--base":
                Base = Value(ref i);
                return Base is null ? "--base needs a git ref" : null;
            case "--slots":
                var slots = Value(ref i);
                if (!int.TryParse(slots, out var n) || n < 1 || n > Batching.SlotCount.Max)
                    return $"--slots takes a whole number from 1 to {Batching.SlotCount.Max}";
                Slots = n;
                return null;
            case "--batch-target":
                var target = Value(ref i);
                if (target is null || !Config.Duration.TryParse(target, out var span) || span.Value <= TimeSpan.Zero)
                    return "--batch-target takes a duration above zero, such as 20s or 1m";
                BatchTarget = span.Value;
                return null;
            case "--events":
                var events = Value(ref i);
                if (events is not ("stdout" or "none")) return "--events takes stdout or none";
                Events = events;
                return null;
            case "--notify":
                var hook = Value(ref i);
                if (hook is null || !(hook == "beagleterm" || hook.StartsWith("beagleterm=", StringComparison.Ordinal)))
                    return "--notify takes beagleterm, or beagleterm=<process to message>";
                BeagleTerm = true;
                if (hook.Length > "beagleterm=".Length) BeagleTermTo = hook["beagleterm=".Length..];
                return null;
            case "--notify-command":
                var command = Value(ref i);
                if (string.IsNullOrWhiteSpace(command)) return "--notify-command needs a shell command";
                Commands.Add(command);
                return null;
            default:
                Took = false;
                return null;
        }
    }
}
