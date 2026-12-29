using Testwalk.Engine;

// Every process this command starts goes through OrphanReaper.Start, so the run may reap the orphans it adopts.
Testwalk.Runs.OrphanReaper.Enabled = true;

// A secret the terminal gives to the program it starts: no test, build or driver gets it.
Environment.SetEnvironmentVariable("OSC7577_TOKEN", null);

// Windows would write the result's JSON in the console's own code page, which has no place for most characters.
if (OperatingSystem.IsWindows()) Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

using var stop = new CancellationTokenSource();
// SIGINT and SIGTERM cancel the run, whose teardown then runs; the process exits with the run's own code.
using var sigint = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });

Testwalk.Notify.ProgramStatus? status = null;
try
{
    return await TestCommand.RunAsync(args, Environment.GetEnvironmentVariable, Environment.CurrentDirectory, TimeProvider.System,
        Testwalk.Runs.RunProcesses.Host.CpuPressure, Console.Out, Console.Error, stop.Token,
        message => status = Testwalk.Notify.ProgramStatus.Begin(message));
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    // A test run reports its own stop. The other commands (`services up` waiting on a container) end here: an exception out of
    // Main is an abort with a core dump, and a stop somebody asked for is not a crash.
    status?.Stopped();
    await Console.Error.WriteLineAsync("testwalk: stopped (SIGINT or SIGTERM) before it finished");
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
