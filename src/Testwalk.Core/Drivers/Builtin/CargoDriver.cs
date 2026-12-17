using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Testwalk.Drivers.Builtin;

/// <summary>
/// Rust's tests through cargo: <c>cargo test --no-run --message-format json</c> builds every test target and names
/// its executable, and each executable lists its own tests (<c>--list --format terse</c>). A run groups the ids by
/// executable and runs it directly with <c>--exact</c> filters, in the package's directory with the variables cargo
/// would set, as cargo-nextest does; each <c>test x ... ok|FAILED|ignored</c> line is told as it is printed, and a
/// failure carries its panic from the run's <c>---- x stdout ----</c> section. The graph is <c>cargo metadata</c>:
/// a changed file reaches the tests of the workspace package it is in and of every workspace package that depends
/// on that one. Arguments: <c>cargo test</c> flags (default <c>--workspace</c>), e.g. <c>-p kw-cli</c>. A test id is
/// <c>&lt;package&gt;/&lt;target&gt;::&lt;test path&gt;</c>, the target <c>lib</c> or <c>&lt;kind&gt;.&lt;name&gt;</c>
/// (<c>test.total</c>, <c>bin.cli</c>). Doc tests have no executable and are not listed.
/// </summary>
public sealed partial class CargoDriver : IBuiltinDriver
{
    private string _root = ".";
    private ImmutableArray<string> _args = ["--workspace"];
    private ImmutableArray<CargoTarget> _targets = [];
    private ImmutableArray<CargoPackage> _packages = [];
    private readonly List<(string Id, string Package)> _listed = [];

    public string Name => "cargo";

    public bool HasGraph => true;

    private sealed record CargoPackage(string Name, string Dir, ImmutableArray<string> PathDeps);

    private sealed record CargoTarget(string Package, string PackageDir, string Label, string Kind, string TargetName, string Executable, string Source)
    {
        /// <summary>The cargo flag that names this target alone.</summary>
        public ImmutableArray<string> Selector => Kind == "lib" ? ["--lib"] : [$"--{Kind}", TargetName];
    }

    public async Task StartAsync(string root, ImmutableArray<string> args, CancellationToken ct)
    {
        _root = root;
        if (!args.IsEmpty) _args = args;
        _packages = await PackagesAsync(ct);
        _targets = await TargetsAsync(ct);
    }

    public async Task<ImmutableArray<DriverTest>> ListAsync(CancellationToken ct)
    {
        var tests = ImmutableArray.CreateBuilder<DriverTest>();
        _listed.Clear();
        foreach (var target in _targets)
        {
            var output = await ToolProcess.OutputAsync([target.Executable, "--list", "--format", "terse"], target.PackageDir, ct, env: EnvOf(target));
            foreach (var line in ToolProcess.Lines(output))
            {
                // "tests::adds: test"; benches and anything else are not tests this driver runs.
                if (!line.EndsWith(": test", StringComparison.Ordinal)) continue;
                var name = line[..^": test".Length];
                var id = $"{target.Package}/{target.Label}::{name}";
                _listed.Add((id, target.Package));
                tests.Add(new DriverTest(id, name, Path.GetRelativePath(_root, target.Source).Replace('\\', '/'), $"{target.Package}/{target.Label}"));
            }
        }
        return tests.ToImmutable();
    }

    public async Task<(int ExitCode, string? Output)> RunAsync(ImmutableArray<string> ids, string reports, Func<DriverEvent, Task> emit, CancellationToken ct)
    {
        var worst = 0;
        foreach (var group in ids.Select(Split).GroupBy(p => p.Target))
        {
            var target = _targets.FirstOrDefault(t => $"{t.Package}/{t.Label}" == group.Key);
            var names = group.Select(p => p.Name).ToArray();
            ImmutableArray<string> Repro(string name) => ["cargo", "test", "-p", target?.Package ?? group.Key.Split('/')[0], .. target?.Selector ?? [], "--", "--exact", name];
            if (target is null)
            {
                foreach (var name in names)
                    await emit(new DriverEvent($"{group.Key}::{name}", DriverOutcome.Fail, null, $"cargo built no test target {group.Key}", null, Repro(name)));
                worst = Math.Max(worst, 1);
                continue;
            }
            var reported = new HashSet<string>(StringComparer.Ordinal);
            var failed = new List<string>();
            var result = await ToolProcess.RunAsync([target.Executable, "--exact", .. names], target.PackageDir, async line =>
            {
                if (TestLine().Match(line) is not { Success: true } m) return;
                var name = m.Groups[1].Value;
                if (!names.Contains(name) || !reported.Add(name)) return;
                switch (m.Groups[2].Value)
                {
                    case "ok":
                        await emit(new DriverEvent($"{group.Key}::{name}", DriverOutcome.Pass, null, null, null, Repro(name)));
                        break;
                    case "ignored":
                        await emit(new DriverEvent($"{group.Key}::{name}", DriverOutcome.Skip, null, null, null, Repro(name)));
                        break;
                    default:
                        // Its panic is printed in the failures section, after every test has run.
                        failed.Add(name);
                        break;
                }
            }, ct, EnvOf(target));
            worst = Math.Max(worst, result.ExitCode);
            var sections = Sections(result.Stdout);
            foreach (var name in failed)
            {
                var text = sections.GetValueOrDefault(name);
                await emit(new DriverEvent($"{group.Key}::{name}", DriverOutcome.Fail, null, PanicOf(text) ?? "failed", text, Repro(name)));
            }
            // An executable that crashed reports nothing more: each test asked of it and not told failed, with its words.
            foreach (var name in names.Where(n => !reported.Contains(n)))
                await emit(new DriverEvent($"{group.Key}::{name}", DriverOutcome.Fail, null,
                    $"the test executable reported no result for {name} (exit {result.ExitCode})", ToolProcess.Tail(result.Printed), Repro(name)));
        }
        return (worst, null);
    }

    public Task<ImmutableArray<string>> GraphAsync(ImmutableArray<string> changed, CancellationToken ct)
    {
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in changed)
        {
            var path = Path.GetFullPath(Path.Combine(_root, file));
            // The innermost package whose directory holds the file.
            if (_packages.Where(p => path.StartsWith(p.Dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .OrderByDescending(p => p.Dir.Length).FirstOrDefault() is { } owner)
                touched.Add(owner.Name);
        }
        // Every workspace package that depends on a touched one, transitively.
        var reached = new HashSet<string>(touched, StringComparer.Ordinal);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var p in _packages.Where(p => !reached.Contains(p.Name) && p.PathDeps.Any(reached.Contains)))
                grew |= reached.Add(p.Name);
        }
        return Task.FromResult(reached.Count == 0 ? ImmutableArray<string>.Empty
            : _listed.Where(t => reached.Contains(t.Package)).Select(t => t.Id).ToImmutableArray());
    }

    private async Task<ImmutableArray<CargoPackage>> PackagesAsync(CancellationToken ct)
    {
        var output = await ToolProcess.OutputAsync(["cargo", "metadata", "--format-version", "1", "--no-deps"], _root, ct);
        using var doc = JsonDocument.Parse(output);
        var packages = ImmutableArray.CreateBuilder<CargoPackage>();
        foreach (var p in doc.RootElement.GetProperty("packages").EnumerateArray())
        {
            var deps = p.TryGetProperty("dependencies", out var d) && d.ValueKind == JsonValueKind.Array
                ? d.EnumerateArray().Where(x => x.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
                    .Select(x => Str(x, "name")!).ToImmutableArray()
                : [];
            packages.Add(new CargoPackage(Str(p, "name")!, Path.GetDirectoryName(Str(p, "manifest_path")!)!, deps));
        }
        return packages.ToImmutable();
    }

    private async Task<ImmutableArray<CargoTarget>> TargetsAsync(CancellationToken ct)
    {
        var output = await ToolProcess.OutputAsync(["cargo", "test", "--no-run", "--message-format", "json", .. _args], _root, ct);
        var targets = ImmutableArray.CreateBuilder<CargoTarget>();
        foreach (var line in ToolProcess.Lines(output))
        {
            if (!line.StartsWith('{')) continue;
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            if (Str(e, "reason") != "compiler-artifact" || Str(e, "executable") is not { } exe) continue;
            if (!e.TryGetProperty("profile", out var profile) || !profile.TryGetProperty("test", out var test) || !test.GetBoolean()) continue;
            var target = e.GetProperty("target");
            var kinds = target.GetProperty("kind").EnumerateArray().Select(k => k.GetString()!).ToArray();
            var name = Str(target, "name")!;
            var kind = kinds.Any(k => k is "lib" or "rlib" or "cdylib" or "dylib" or "staticlib" or "proc-macro") ? "lib" : kinds[0];
            if (kind is not ("lib" or "bin" or "test" or "example")) continue;
            var dir = Path.GetDirectoryName(Str(e, "manifest_path")!)!;
            var package = _packages.FirstOrDefault(p => p.Dir == dir)?.Name ?? name;
            targets.Add(new CargoTarget(package, dir, kind == "lib" ? "lib" : $"{kind}.{name}", kind, name, exe, Str(target, "src_path")!));
        }
        return targets.ToImmutable();
    }

    private Dictionary<string, string> EnvOf(CargoTarget target) => new()
    {
        ["CARGO_MANIFEST_DIR"] = target.PackageDir,
        ["CARGO_PKG_NAME"] = target.Package,
        ["RUST_BACKTRACE"] = Environment.GetEnvironmentVariable("RUST_BACKTRACE") ?? "0",
    };

    /// <summary>Each <c>---- name stdout ----</c> section of libtest's failures, by test name.</summary>
    private static Dictionary<string, string> Sections(string stdout)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        string? current = null;
        var text = new StringBuilder();
        void Close()
        {
            if (current is not null) sections[current] = text.ToString().Trim();
            current = null;
            text.Clear();
        }
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (SectionHeader().Match(line) is { Success: true } h)
            {
                Close();
                current = h.Groups[1].Value;
                continue;
            }
            if (current is not null && (line == "failures:" || line.StartsWith("test result:", StringComparison.Ordinal)))
            {
                Close();
                continue;
            }
            if (current is not null) text.AppendLine(line);
        }
        Close();
        return sections;
    }

    /// <summary>The panic's message: the line after <c>panicked at file:line:col:</c> (Rust 1.73 on), else the line itself.</summary>
    private static string? PanicOf(string? text)
    {
        if (text is null) return null;
        var lines = text.Split('\n').Select(l => l.Trim()).ToArray();
        var at = Array.FindIndex(lines, l => l.Contains("panicked at", StringComparison.Ordinal));
        if (at < 0) return lines.FirstOrDefault(l => l.Length > 0);
        var next = lines.Skip(at + 1).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("note:", StringComparison.Ordinal));
        return next is not null && lines[at].EndsWith(':') ? next : lines[at];
    }

    private static (string Target, string Name) Split(string id)
    {
        var slash = id.IndexOf('/');
        var sep = id.IndexOf("::", slash < 0 ? 0 : slash, StringComparison.Ordinal);
        return sep < 0 ? (id, id) : (id[..sep], id[(sep + 2)..]);
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // A #[should_panic] test's line carries " - should panic" between its name and the dots.
    [GeneratedRegex(@"^test (\S+)(?: - should panic)? \.\.\. (ok|FAILED|ignored)\b")]
    private static partial Regex TestLine();

    [GeneratedRegex(@"^---- (\S+) stdout ----$")]
    private static partial Regex SectionHeader();
}
