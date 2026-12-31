using Testwalk.Engine;

// Every process this command starts goes through OrphanReaper.Start, so the run may reap the orphans it adopts.
Testwalk.Runs.OrphanReaper.Enabled = true;

// A secret the terminal gives to the program it starts: no test, build or driver gets it.
Environment.SetEnvironmentVariable("OSC7577_TOKEN", null);

// Windows would write the result's JSON in the console's own code page, which has no place for most characters.
if (OperatingSystem.IsWindows()) Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

using var stop = new CancellationTokenSource();
// SIGINT and SIGTERM cancel the run, whose teardown then runs; the process exits with the run's own code.
void Stop(System.Runtime.InteropServices.PosixSignalContext signal)
{
    signal.Cancel = true;
    try
    {
        stop.Cancel();
    }
    catch (AggregateException e)
    {
        // What was to be told of the cancel threw, here on the signal's own thread, where it would abort the process. All were told.
        Console.Error.WriteLine($"testwalk: stopping: {e.InnerException?.Message}");
    }
}
using var sigint = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, Stop);
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, Stop);

Testwalk.Notify.ProgramStatus? status = null;
try
{
    return await TestCommand.RunAsync(args, Environment.GetEnvironmentVariable, Environment.CurrentDirectory, TimeProvider.System,
        Testwalk.Runs.RunProcesses.Host.CpuPressure, Console.Out, Console.Error, stop.Token,
        message => status = Testwalk.Notify.ProgramStatus.Begin(message));
}
catch (Exception e) when (stop.IsCancellationRequested)
{
    // A test run reports its own stop. The other commands (`services up` waiting on a container) end here: an exception out of
    // Main is an abort with a core dump, and a stop somebody asked for is not a crash. What stops testwalk also takes away what it
    // works with (its children, its temporary directory), so whatever is thrown from then on is the stop's.
    status?.Stopped();
    await Console.Error.WriteLineAsync("testwalk: stopped (SIGINT or SIGTERM) before it finished"
        + (e is OperationCanceledException ? "" : $" ({e.GetType().Name}: {e.Message})"));
    return Testwalk.Reports.CheckCli.StoppedExit;
}
catch
{
    status?.Failed("testwalk itself failed");
    throw;
}
finally
{
    status?.Dispose();
}
