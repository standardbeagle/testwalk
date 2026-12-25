using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Testwalk.Scheduling;

namespace Testwalk.Tests;

/// <summary>What the model of the notes does not walk: a crash's half line, age, two tests, and what names a run's inputs.</summary>
public sealed class KeptResultsTests
{
    private static KeptResults? Open(string path, bool resume = true, TimeProvider? time = null) =>
        KeptResults.Open(path, "run", resume, "tree", _ => Task.FromResult<string?>("tree"), time, TimeSpan.FromHours(100));

    private static async Task Note(string path, params string[] tests)
    {
        await using var kept = Open(path)!;
        foreach (var test in tests) await kept.PassedAsync("unit", test, 0.5, TimeSpan.FromSeconds(3), CancellationToken.None);
        await kept.SettleAsync(CancellationToken.None);
    }

    private static string[] Names(KeptResults kept) => [.. kept.Kept.Select(k => k.Test).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_half_line_ends_the_notes_and_the_next_line_is_whole()
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "k.jsonl");
        await Note(path, "a", "b");
        await File.WriteAllBytesAsync(path, (await File.ReadAllBytesAsync(path))[..^9]);

        await Note(path, "c");

        await using var kept = Open(path)!;
        Assert.Equal(["a", "c"], Names(kept));
        Assert.All(kept.Kept, k => Assert.Equal((0.5, 3), (k.Seconds, k.Wall)));
    }

    [Fact]
    public async Task A_pass_that_is_reported_otherwise_later_is_no_proof_even_when_it_passes_again()
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "k.jsonl");
        await using (var run = Open(path)!)
        {
            await run.PassedAsync("unit", "a", null, TimeSpan.Zero, CancellationToken.None);
            await run.PassedAsync("unit", "b", null, TimeSpan.Zero, CancellationToken.None);
            await run.SettleAsync(CancellationToken.None);
            await run.NotPassedAsync("unit", "a");
            await run.PassedAsync("unit", "a", null, TimeSpan.Zero, CancellationToken.None);
            await run.SettleAsync(CancellationToken.None);
        }

        await using var kept = Open(path)!;
        Assert.Equal(["b"], Names(kept));
    }

    [Fact]
    public async Task Old_notes_and_notes_nobody_asked_to_go_on_from_are_cleared()
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "k.jsonl");
        await Note(path, "a");
        await using (var late = Open(path, time: new FakeTimeProvider(DateTimeOffset.UtcNow + KeptResults.MaxAge + TimeSpan.FromMinutes(1)))!) Assert.Empty(late.Kept);
        await using (var after = Open(path)!) Assert.Empty(after.Kept);

        await Note(path, "a");
        await using (var fresh = Open(path, resume: false)!) Assert.Empty(fresh.Kept);
        Assert.Equal(0, new FileInfo(path).Length);
    }

    [Fact]
    public async Task Pruning_leaves_notes_that_are_held_or_young()
    {
        using var temp = new TempDir();
        string Named(string name) => Path.Combine(temp.Path, name + ".jsonl");
        foreach (var name in new[] { "old", "held", "young" }) await Note(Named(name), "a");
        await using (var held = Open(Named("held"))!)
        {
            foreach (var name in new[] { "old", "held" }) File.SetLastWriteTimeUtc(Named(name), DateTime.UtcNow - KeptResults.MaxAge - TimeSpan.FromHours(1));
            KeptResults.Prune(temp.Path, DateTimeOffset.UtcNow);
        }
        Assert.Equal(["held.jsonl", "young.jsonl"], Directory.GetFiles(temp.Path).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_tree_is_told_by_what_is_in_it_and_the_key_by_what_was_asked_for()
    {
        using var temp = new TempDir();
        string At(string name) => Path.Combine(temp.Path, name);
        void Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = temp.Path };
            foreach (var arg in new[] { "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false" }.Concat(args)) start.ArgumentList.Add(arg);
            using var git = Process.Start(start)!;
            git.WaitForExit();
            Assert.Equal(0, git.ExitCode);
        }
        Task<string?> Tree() => RunInputs.TreeAsync(temp.Path, CancellationToken.None);

        Assert.Null(await Tree());
        Git("init", "-q");
        File.WriteAllText(At("a b.txt"), "1");
        File.WriteAllText(At(".gitignore"), "ignored\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "x");
        var clean = await Tree();
        Assert.NotNull(clean);
        File.WriteAllText(At("ignored"), "x");
        Assert.Equal(clean, await Tree());
        File.WriteAllText(At("a b.txt"), "2");
        var edited = await Tree();
        File.WriteAllText(At("a b.txt"), "3");
        var editedAgain = await Tree();
        File.WriteAllText(At("new"), "1");
        var added = await Tree();
        File.WriteAllText(At("new"), "2");
        var addedOther = await Tree();
        File.Delete(At("a b.txt"));
        var removed = await Tree();
        Assert.All(new[] { edited, editedAgain, added, addedOther, removed }, Assert.NotNull);
        Assert.Equal(6, new[] { clean, edited, editedAgain, added, addedOther, removed }.Distinct().Count());

        string Key(string[] tiers, string[] selection, string? node = null) =>
            RunInputs.Key("tree", temp.Path, tiers, selection, n => n == "NODE_ENV" ? node : null);
        Assert.Equal(Key([], []), Key([], []));
        Assert.Equal(4, new[] { Key([], []), Key(["unit"], []), Key([], ["unit"]), Key([], [], "production") }.Distinct().Count());
    }
}
