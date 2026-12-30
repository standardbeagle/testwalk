using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Testwalk.Engine;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Models;

/// <summary>
/// <c>testwalk init models [stack] [--name entity]</c>: a <c>models</c> directory with one starter lifecycle model, a
/// statewalk driver skeleton for the project's stack (for Python, Node and Go on a kit that speaks the protocol), and the tier that checks the model and drives the
/// product through it, which fails until the driver reaches the product. A kw app gets its <c>kw check</c> and <c>kw verify</c> lines instead: its
/// statechart is its model. Files that exist are kept; the test file is created, or the tiers appended to it, or,
/// when it already has a <c>models</c> tier, printed for the reader to merge. <c>--seams</c> adds the pause points
/// a race model drives the code through, for Go, Node, Python, Rust and C++, with the test that a normal build holds none of them.
/// </summary>
public static partial class ModelsInit
{
    public static readonly ImmutableArray<string> Stacks = ["dotnet", "ts", "go", "cpp", "rust", "python", "kw"];

    /// <param name="docker">Whether this host has docker: without it the TLC line is written as a comment, so that the first run needs nothing more.</param>
    public static IEnumerable<string> Init(string repo, ImmutableArray<string> args, bool docker = true)
    {
        string? stack = null, name = null;
        var seams = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--name" && i + 1 < args.Length) name = args[++i];
            else if (args[i] == "--seams") seams = true;
            else if (Stacks.Contains(args[i]) && stack is null) stack = args[i];
            else throw new AdapterInitRefusedException($"init models takes a stack ({string.Join(", ", Stacks)}), --name <entity> and --seams; '{args[i]}' is none of them");
        }
        name ??= "item";
        if (!EntityName().IsMatch(name)) throw new AdapterInitRefusedException($"--name '{name}' is not an entity name: lower-case letters, digits and '-', starting with a letter");
        var written = new List<string>();
        stack ??= Detect(repo);
        if (stack is null && OtherLanguage(repo) is { } marker)
        {
            if (seams) throw new AdapterInitRefusedException($"{marker} says this project is in a language testwalk has no pause points for; it has them for {string.Join(", ", Templates.SeamStacks)}, and for .NET they are the package Statewalk.Seams");
            stack = "python";
            written.Add($"{marker} says this project is in a language testwalk writes no driver for, so the driver is a Python script: "
                + "it uses your product from outside, by its routes or commands, whatever it is written in");
        }
        if (stack is null) throw new AdapterInitRefusedException(
            $"no project file found here to tell the language by; name the driver's: init models {string.Join("|", Stacks)} "
            + "(python suits a product in any language: the driver uses it from outside, by its routes or commands)");

        if (seams && !Templates.Embeds(stack, "seams"))
            throw new AdapterInitRefusedException($"--seams writes pause points for {string.Join(", ", Templates.SeamStacks)}, and the stack here is {stack}" + (stack == "dotnet" ? "; for .NET they are the package Statewalk.Seams" : ""));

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
            // The kit belongs to the skeleton written on it: beside a driver that was there before, its Go names could clash.
            var kit = files.Any(f => File.Exists(Path.Combine(repo, f.Path))) ? [] : Templates.Embedded(stack, "kit").ToList();
            foreach (var (path, content) in files.Concat(kit)) Write(path, content);
            if (seams)
                foreach (var (path, content) in Templates.Embedded(stack, "seams")) Write(path, content);
            tiers = Templates.Tiers(name, driver, docker);
            if (!docker) written.Add("docker is not on this host's PATH, so the `statewalk \"tlc\"` line is a comment for now; `statewalk check` explores the same states without it");
        }

        var plan = ModuleMap.PathIn(repo);
        if (!File.Exists(plan))
        {
            File.WriteAllText(Path.Combine(repo, ModuleMap.TestwalkFileName), tiers);
            written.Add($"wrote {ModuleMap.TestwalkFileName} with the models tier");
        }
        else if (File.ReadAllText(plan).Contains("tier \"models\"", StringComparison.Ordinal))
            written.Add($"{Path.GetFileName(plan)} already has a models tier; merge these lines into it:\n{tiers}");
        else
        {
            File.AppendAllText(plan, "\n" + tiers);
            written.Add($"appended the models tier to {Path.GetFileName(plan)}");
        }
        if (stack != "kw")
        {
            written.Add($"next: statewalk check models/{name}.kdl, then testwalk: the models tier fails until the driver reaches the product");
            written.Add("then bind each action in the driver to the product's public surface; an unbound one answers unsupported, which statewalk reports as not checked, never as passed");
        }
        if (seams)
            written.Add($"pause points: {Templates.SeamsNext(stack)}");
        else if (Templates.Embeds(stack, "seams"))
            written.Add($"for a race model that stops the code between two steps: testwalk init models {stack} --seams");
        written.Add(HostTools.NoRunOn(HostTools.ThisSystem) is { } elsewhere
            ? $"to run the tiers: {elsewhere}"
            : "then: testwalk hook install, so each commit runs the checks it reaches (testwalk fast --staged)");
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
        if (Has("pyproject.toml") || Has("setup.py") || Has("manage.py")) return "python";
        if (Has("package.json")) return "ts";
        if (Has("requirements.txt")) return "python";
        return null;
    }

    /// <summary>The project file of a language there is no driver skeleton for, or null.</summary>
    private static string? OtherLanguage(string repo) =>
        new[] { "pom.xml", "build.gradle", "build.gradle.kts", "Gemfile", "composer.json", "mix.exs", "Package.swift" }
            .FirstOrDefault(f => File.Exists(Path.Combine(repo, f)));

    [GeneratedRegex("^[a-z][a-z0-9-]*$")]
    private static partial Regex EntityName();
}
