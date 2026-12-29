namespace Testwalk.Tests;

/// <summary>
/// samples/customer-panel and samples/notes-autosave, the React examples, run through statewalk's React-hooks
/// driver kit under Vitest: their unit tests pass, the model finds the bug, the documented one-line fix passes, and
/// the README and the docs page quote the runs as they are. Needs Node and network for npm install.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class ReactHookSampleTests
{
    private const string PanelRed = "statewalk run models/use-customer.kdl: 22 passed, 31 failed, 0 not checked";
    private const string PanelGreen = "statewalk run models/use-customer.kdl: 53 passed, 0 failed, 0 not checked";
    private const string PanelPath = "path: mount on h1 as agent → rerender on h1 as agent → resolve on r2 as api → resolve on r1 as api";
    private const string NotesRed = "statewalk run models/note-editor.kdl: 11 passed, 2 failed, 0 not checked";
    private const string NotesGreen = "statewalk run models/note-editor.kdl: 13 passed, 0 failed, 0 not checked";
    private const string NotesPath = "path: mount on h1 as writer → edit on h1 as writer → open_b on h1 as writer → autosave on h1 as time";

    [Fact]
    public async Task An_answer_for_the_customer_selected_before_shows_after_the_newer_one()
    {
        using var sample = new SampleGround("customer-panel");

        var run = await sample.RunAsync([], minutes: 10);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.StartsWith("unit  4 tests", StringComparison.Ordinal) && l.EndsWith("ok", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.Contains(PanelRed, StringComparison.Ordinal));
        Assert.Contains(run.Of("fail"), e => e.GetProperty("test").GetString() == "run models/use-customer.kdl > resolve r2: Pending -> Resolved, then resolve r1: Superseded -> Ignored"
            && e.GetProperty("message").GetString()!.StartsWith("data-mismatch: h1.shown expected 'r2', observed 'r1', h1.stale expected 0, observed 1; " + PanelPath, StringComparison.Ordinal));
        Assert.Contains(run.Of("fail"), e => e.GetProperty("message").GetString()!.Contains("h1.lateUpdates expected 0, observed 1", StringComparison.Ordinal));
        ExampleSamples.Quoted("customer-panel", PanelRed);
        ExampleSamples.Quoted("customer-panel", PanelPath);
    }

    [Fact]
    public async Task Passing_the_signal_to_fetch_makes_every_order_pass()
    {
        using var sample = new SampleGround("customer-panel");
        ExampleSamples.Fix(sample, "src/use-customer.ts", "    fetch(`/api/customers/${encodeURIComponent(id)}`)\n",
            "    fetch(`/api/customers/${encodeURIComponent(id)}`, { signal: controller.signal })\n");

        var run = await sample.RunAsync([], minutes: 10);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains(PanelGreen, StringComparison.Ordinal));
        ExampleSamples.Quoted("customer-panel", PanelGreen);
    }

    [Fact]
    public async Task A_pending_autosave_writes_the_old_note_s_text_over_the_note_just_opened()
    {
        using var sample = new SampleGround("notes-autosave");

        var run = await sample.RunAsync([], minutes: 10);

        Assert.True(run.Exit == 1, run.ToString());
        Assert.Contains(run.Lines, l => l.StartsWith("unit  4 tests", StringComparison.Ordinal) && l.EndsWith("ok", StringComparison.Ordinal));
        Assert.Contains(run.Lines, l => l.Contains(NotesRed, StringComparison.Ordinal));
        Assert.All(run.Of("fail"), e => Assert.StartsWith(
            "data-mismatch: h1.aText expected 'groceries, milk', observed 'groceries', h1.bText expected 'standup notes', observed 'groceries, milk'; " + NotesPath,
            e.GetProperty("message").GetString(), StringComparison.Ordinal));
        ExampleSamples.Quoted("notes-autosave", NotesRed);
        ExampleSamples.Quoted("notes-autosave", NotesPath);
    }

    [Fact]
    public async Task Saving_to_the_note_the_text_was_typed_in_passes()
    {
        using var sample = new SampleGround("notes-autosave");
        ExampleSamples.Fix(sample, "src/use-note-editor.ts", "      api.save(idRef.current, text)", "      api.save(id, text)");

        var run = await sample.RunAsync([], minutes: 10);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains(NotesGreen, StringComparison.Ordinal));
        ExampleSamples.Quoted("notes-autosave", NotesGreen);
    }

    [Theory]
    [InlineData("customer-panel", "models/use-customer.kdl", "use_customer.mmd", "models/use-customer.mmd")]
    [InlineData("notes-autosave", "models/note-editor.kdl", "note_editor.mmd", "models/note-editor.mmd")]
    public async Task The_committed_diagram_is_the_one_the_model_draws(string name, string model, string drawn, string committed)
    {
        using var sample = new SampleGround(name);
        sample.Write("testwalk.kdl", $"tier \"models\" {{\n  statewalk \"check\" \"{model}\" \"--out\" \"drawn\"\n}}\n" + SampleGround.DrivenElsewhere(model));

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Equal(File.ReadAllText(Path.Combine(sample.Repo, committed)), File.ReadAllText(Path.Combine(sample.Repo, "drawn", drawn)));
    }
}
