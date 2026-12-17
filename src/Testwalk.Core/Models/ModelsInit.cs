using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Models;

/// <summary>
/// <c>testwalk init models [stack] [--name entity]</c>: a <c>models</c> directory with one starter lifecycle model, a
/// statewalk driver skeleton for the project's stack, and the tier lines that check the model on every run and drive
/// the product through it on demand. A kw app gets its <c>kw check</c> and <c>kw verify</c> lines instead: its
/// statechart is its model. Files that exist are kept; the test file is created, or the tiers appended to it, or,
/// when it already has a <c>models</c> tier, printed for the reader to merge.
/// </summary>
public static partial class ModelsInit
{
    public static readonly ImmutableArray<string> Stacks = ["dotnet", "ts", "go", "cpp", "rust", "kw"];

    public static IEnumerable<string> Init(string repo, ImmutableArray<string> args)
    {
        string? stack = null, name = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--name" && i + 1 < args.Length) name = args[++i];
            else if (Stacks.Contains(args[i]) && stack is null) stack = args[i];
            else throw new AdapterInitRefusedException($"init models takes a stack ({string.Join(", ", Stacks)}) and --name <entity>; '{args[i]}' is neither");
        }
        name ??= "item";
        if (!EntityName().IsMatch(name)) throw new AdapterInitRefusedException($"--name '{name}' is not an entity name: lower-case letters, digits and '-', starting with a letter");
        stack ??= Detect(repo) ?? throw new AdapterInitRefusedException(
            $"no stack found here (a .sln/.csproj, package.json, go.mod, CMakeLists.txt, Cargo.toml or a .kw app); name one: init models {string.Join("|", Stacks)}");

        var written = new List<string>();
        void Write(string relative, string content)
        {
            var path = Path.Combine(repo, relative);
            if (File.Exists(path))
            {
                written.Add($"kept {relative}, which exists");
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content.Replace("\r", ""));
            written.Add($"wrote {relative}");
        }

        string tiers;
        if (stack == "kw")
        {
            var app = Directory.EnumerateFiles(repo, "*.kw", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).Order(StringComparer.Ordinal).FirstOrDefault()
                ?? throw new AdapterInitRefusedException("init models kw runs where the app's .kw source is; there is none here");
            tiers = Templates.KwTiers(app!);
        }
        else
        {
            var machine = string.Concat(name.Split('-').Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
            Write($"models/{name}.kdl", Templates.Model(name, machine));
            Write("models/README.md", Templates.Readme(name));
            var (files, driver) = Templates.Driver(stack, name, machine);
            foreach (var (path, content) in files) Write(path, content);
            tiers = Templates.Tiers(name, driver);
        }

        var plan = ModuleMap.PathIn(repo);
        if (!File.Exists(plan))
        {
            File.WriteAllText(Path.Combine(repo, ModuleMap.TestwalkFileName), tiers);
            written.Add($"wrote {ModuleMap.TestwalkFileName} with the models tiers");
        }
        else if (File.ReadAllText(plan).Contains("tier \"models\"", StringComparison.Ordinal))
            written.Add($"{Path.GetFileName(plan)} already has a models tier; merge these lines into it:\n{tiers}");
        else
        {
            File.AppendAllText(plan, "\n" + tiers);
            written.Add($"appended the models tiers to {Path.GetFileName(plan)}");
        }
        if (stack != "kw")
        {
            written.Add($"next: statewalk check models/{name}.kdl, then statewalk gen models/{name}.kdl --out models/features (commit the features)");
            written.Add("then bind each action in the driver to the product's public surface; an unbound one answers unsupported, which statewalk reports as not checked, never as passed");
        }
        written.Add("then: testwalk hook install, so each commit runs the checks it reaches (testwalk fast --staged)");
        return written;
    }

    /// <summary>The stack the repository's own files name, most specific first.</summary>
    public static string? Detect(string repo)
    {
        bool Has(string pattern) => Directory.EnumerateFiles(repo, pattern, SearchOption.TopDirectoryOnly).Any();
        if (Has("*.kw")) return "kw";
        if (Has("Cargo.toml")) return "rust";
        if (Has("go.mod")) return "go";
        if (Has("*.sln") || Has("*.slnx") || Has("*.csproj")) return "dotnet";
        if (Has("CMakeLists.txt")) return "cpp";
        if (Has("package.json")) return "ts";
        return null;
    }

    [GeneratedRegex("^[a-z][a-z0-9-]*$")]
    private static partial Regex EntityName();
}
