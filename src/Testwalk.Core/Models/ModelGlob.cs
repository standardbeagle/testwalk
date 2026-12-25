using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Testwalk.Engine;

namespace Testwalk.Models;

/// <summary>
/// A <c>statewalk</c> node's model may be a glob over one directory (<c>statewalk "check" "models/*.kdl"</c>): the node
/// stands for one node per matching file, in ordinal order, each with the id a node naming that file would have
/// (<c>check models/order.kdl</c>), so history carries over; the test file itself is never one of them. <c>{model}</c> in the node's other words is the model's file
/// name without its extension (<c>"--out" "{reports}/features/{model}"</c>), in a node with one model as well.
/// A project whose models live in one directory then names each kind of node once, and a branch that adds a model
/// touches no line another such branch touches.
/// </summary>
public static class ModelGlob
{
    public const string ModelPlaceholder = "{model}";

    /// <summary>Whether <paramref name="model"/> is a glob: it holds <c>*</c> or <c>?</c>.</summary>
    public static bool IsGlob(string model) => model.AsSpan().IndexOfAny('*', '?') >= 0;

    /// <summary>
    /// The checks a <c>statewalk &lt;command&gt; &lt;model&gt; &lt;rest&gt;</c> node on <paramref name="line"/> stands for, its
    /// glob matched in <paramref name="directory"/> (the test file's). Refused: a wildcard outside the file name, a
    /// glob that matches no file, and <c>{model}</c> in the model itself.
    /// </summary>
    public static ImmutableArray<ModelCheck> Expand(string command, ImmutableArray<string> args, int line, string directory)
    {
        var model = args[0];
        if (model.Contains(ModelPlaceholder, StringComparison.Ordinal))
            throw new TestPlanRefusedException(line, $"statewalk {command}: {ModelPlaceholder} stands for the model in the words after it, not in the model");
        if (!IsGlob(model)) return [new ModelCheck(command, Substitute(args, model), line)];

        var slash = model.LastIndexOf('/');
        var dir = slash < 0 ? "" : model[..slash];
        var pattern = model[(slash + 1)..];
        if (IsGlob(dir))
            throw new TestPlanRefusedException(line,
                $"statewalk {command} '{model}': a glob matches files in one directory; put * or ? in the file name only (\"models/*.kdl\")");
        if (pattern.Length == 0)
            throw new TestPlanRefusedException(line, $"statewalk {command} '{model}' names a directory; match its models (\"{model}*.kdl\")");

        var matcher = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var root = Path.Combine(directory, dir.Length == 0 ? "." : dir);
        var names = Directory.Exists(root)
            ? Directory.EnumerateFiles(root).Select(Path.GetFileName).OfType<string>()
                // The test file is never a model, though "*.kdl" beside it matches it.
                .Where(n => matcher.IsMatch(n) && !(dir.Length == 0 && n is Reports.ModuleMap.TestwalkFileName or Reports.ModuleMap.FileName))
                .Order(StringComparer.Ordinal).ToArray()
            : [];
        if (names.Length == 0)
            throw new TestPlanRefusedException(line, $"statewalk {command} '{model}' matches no file in {(dir.Length == 0 ? "the test file's directory" : dir)}");

        return [.. names.Select(name =>
        {
            var path = dir.Length == 0 ? name : $"{dir}/{name}";
            return new ModelCheck(command, Substitute([path, .. args[1..]], path), line)
            {
                Slot = $"{line}-{Path.GetFileNameWithoutExtension(name)}",
            };
        })];
    }

    private static ImmutableArray<string> Substitute(ImmutableArray<string> args, string model)
    {
        var stem = Path.GetFileNameWithoutExtension(model);
        return [args[0], .. args[1..].Select(a => a.Replace(ModelPlaceholder, stem, StringComparison.Ordinal))];
    }
}
