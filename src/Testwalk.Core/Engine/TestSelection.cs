using System.Collections.Immutable;
using Testwalk.Drivers;

namespace Testwalk.Engine;

/// <summary>
/// One item of <c>--select</c> as it was typed, and, when it names a file or folder that exists, its <see cref="Path"/> from the test
/// file's directory with <c>/</c> (empty for that directory itself); null for a name.
/// </summary>
public sealed record SelectedItem(string Text, string? Path)
{
    /// <summary>Whether <paramref name="file"/> is the item's file or lies under its folder.</summary>
    public bool Holds(string file) => Path is { } path
        && (path.Length == 0 || file == path || file.StartsWith(path + "/", StringComparison.Ordinal));
}

/// <summary>
/// What <c>--select</c> asks for: test files, folders, and tests by id or name. An item that names an existing file or folder is a path
/// and nothing else. It says which listed tests are meant, and which tiers cannot hold any, before anything has been started.
/// </summary>
public sealed class TestSelection
{
    /// <summary>Why a tier that holds none of the selection does not run.</summary>
    public const string NoTest = "no selected test is in it";

    private TestSelection(ImmutableArray<SelectedItem> items) => Items = items;

    /// <summary>The items in the order typed; empty when nothing was selected, which means every test.</summary>
    public ImmutableArray<SelectedItem> Items { get; }

    public bool IsEmpty => Items.IsEmpty;

    /// <summary>Reads <paramref name="items"/>; a relative path is from <paramref name="repo"/>, the directory the test file is in.</summary>
    public static TestSelection Read(string repo, IEnumerable<string> items) => new([.. items.Select(i => new SelectedItem(i, PathOf(repo, i)))]);

    private static string? PathOf(string repo, string item)
    {
        if (item.Length == 0 || item.Contains('\0')) return null;
        var root = Path.GetFullPath(repo);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item, root));
        if (!File.Exists(full) && !Directory.Exists(full)) return null;
        var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
        return relative == "." ? "" : relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative;
    }

    /// <summary>
    /// The listed tests the selection means: a path those whose file it holds, a name those whose id or name equals it or whose id
    /// contains it. A test whose driver names no file is matched by id for a path too, since nothing else says where it is.
    /// </summary>
    public ImmutableArray<DriverTest> Of(ImmutableArray<DriverTest> listed) =>
        IsEmpty ? listed : [.. listed.Where(t => Items.Any(i =>
            i.Path is { } path ? t.File is { } file ? i.Holds(file) : t.Id.Contains(path, StringComparison.Ordinal)
            : t.Id == i.Text || t.Name == i.Text || t.Id.Contains(i.Text, StringComparison.Ordinal)))];

    /// <summary>
    /// Whether <paramref name="tier"/> holds no selected test for certain, told without starting anything: a models tier none of whose
    /// nodes is picked, or a tier with a <c>runner</c> that owns none of the items. A driver tier is known only once its driver has listed.
    /// </summary>
    public bool RulesOut(TestTier tier, string repo) => !IsEmpty
        && (!tier.Models.IsEmpty ? Models.ModelsTier.Picked(tier.Models, [.. Items.Select(i => i.Text)]).Count == 0
            : tier.Runner is { } runner && RunnerFilter.Of(runner, repo, tier.Run.Argv, this) is null);
}
