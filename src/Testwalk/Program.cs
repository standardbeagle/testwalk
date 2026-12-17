using Testwalk.Engine;

// Every process this command starts goes through OrphanReaper.Start, so the run may reap the orphans it adopts.
Testwalk.Runs.OrphanReaper.Enabled = true;

using var stop = new CancellationTokenSource();
// SIGINT and SIGTERM cancel the run, whose teardown then runs; the process exits with the run's own code.
using var sigint = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });

return await TestCommand.RunAsync(args, Environment.GetEnvironmentVariable, Environment.CurrentDirectory, TimeProvider.System,
    new CpuPressure(), Console.Out, Console.Error, stop.Token);
