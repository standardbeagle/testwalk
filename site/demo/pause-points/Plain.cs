// The plain concurrent test, many times over: start both calls at once, wait for both, and compare what each side was
// told with what the job says. No pause points: it runs against the normal build.   dotnet run -c Release -- <times>
using Jobs;

var times = int.Parse(args[0]);
var wrong = 0;
for (var i = 0; i < times; i++)
{
    var store = new JobStore();
    store.Start("j1");
    var complete = Task.Run(() => new Worker(store).Complete("j1", "42 rows"));
    var cancel = Task.Run(() => new Canceller(store).Cancel("j1"));
    await Task.WhenAll(complete, cancel);
    var state = store.Get("j1").State;
    if (await complete == Completion.Completed && state != JobState.Completed
        || await cancel == Cancellation.Cancelled && state != JobState.Cancelled) wrong++;
}
Console.WriteLine($"{wrong} of {times} lost a write");
