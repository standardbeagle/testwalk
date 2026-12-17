using System.Collections.Immutable;
using Testwalk.Engine;

namespace Testwalk.Notify;

public static class Notifiers
{
    /// <summary>
    /// The run's notifier: the JSON line on stdout (unless <c>--events none</c>), the human line on stderr, BeagleTerm
    /// when asked for (<c>--notify beagleterm</c>, the plan's <c>notify "beagleterm"</c>, or <c>TESTWALK_NOTIFY=beagleterm</c>)
    /// and <c>beaglectl</c> is on PATH, and each command hook (<c>--notify-command</c>, <c>notify-command</c>).
    /// </summary>
    public static Notifier For(RunFlags flags, TestPlan plan, Func<string, string?> environment, string workingDirectory, TextWriter stdout, TextWriter stderr)
    {
        var sinks = ImmutableArray.CreateBuilder<IEventSink>();
        if (flags.Events == "stdout") sinks.Add(new JsonLineSink(stdout));
        sinks.Add(new HumanLineSink(stderr));
        var wantsBeagleTerm = flags.BeagleTerm || plan.Notify.Any(n => n.Kind == "beagleterm") || environment("TESTWALK_NOTIFY") == "beagleterm";
        if (wantsBeagleTerm)
        {
            var to = flags.BeagleTermTo ?? plan.Notify.FirstOrDefault(n => n.Kind == "beagleterm")?.Value ?? environment("TESTWALK_BEAGLETERM_TO");
            if (BeagleTermSink.Find(environment("PATH"), to, workingDirectory) is { } beagleterm) sinks.Add(beagleterm);
            else stderr.WriteLine("testwalk: BeagleTerm notification asked for, but beaglectl is not on PATH; it is off");
        }
        foreach (var command in flags.Commands.Concat(plan.Notify.Where(n => n.Kind == "command").Select(n => n.Value!)))
            sinks.Add(new CommandSink(command, workingDirectory));
        return new Notifier(sinks.ToImmutable(), stderr);
    }
}

/// <summary>A notification hook the plan declares: <c>notify "beagleterm" ["&lt;to&gt;"]</c> or <c>notify-command "&lt;shell command&gt;"</c>.</summary>
public sealed record NotifyHook(string Kind, string? Value);
