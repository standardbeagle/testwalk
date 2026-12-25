using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Testwalk.Git;
using Testwalk.Reports;
using Testwalk.Runs;

namespace Testwalk.Scheduling;

/// <summary>
/// What a run's results hold for: the tree (the commit, and the contents of everything git sees as changed or untracked),
/// the checkout's path (what git ignores in it is not read), the host, testwalk itself, the tools on PATH, the variables
/// that commonly change a result, and the tiers and selection asked for.
/// Not in it, so named here: files git ignores, the state of shared services, and any other variable.
/// </summary>
public static class RunInputs
{
    /// <summary>More changed bytes than this are not read: such a tree has no digest, and nothing is kept for it.</summary>
    public const long MaxChangedBytes = 256L * 1024 * 1024;

    private static readonly string[] Tools =
        ["dotnet", "go", "node", "npm", "npx", "pnpm", "cargo", "rustc", "ctest", "cmake", "python3", "java", "docker", "statewalk", "kw"];

    // Never the ones a scheduler sets from the room a run was given (GOMAXPROCS, DOTNET_PROCESSOR_COUNT): they change speed only.
    private static readonly string[] Variables =
        ["CI", "TZ", "LANG", "LC_ALL", "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT", "NODE_ENV", "NODE_OPTIONS", "GOOS", "GOARCH", "CGO_ENABLED", "RUSTFLAGS"];

    /// <summary>The digest of the working tree at <paramref name="repo"/>, or null when it cannot be told (no git, a changed submodule, too much changed).</summary>
    public static async Task<string?> TreeAsync(string repo, CancellationToken ct)
    {
        try
        {
            var root = (await GitRunner.RunAsync(repo, ["rev-parse", "--show-toplevel"], ct)).TrimEnd('\n');
            var head = (await GitRunner.RunAsync(root, ["rev-parse", "HEAD"], ct)).Trim();
            var status = await GitRunner.RunAsync(root, ["--no-optional-locks", "status", "--porcelain=v2", "-z", "--untracked-files=all", "--ignore-submodules=none", "--no-renames"], ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Add(hash, head);
            Add(hash, status);
            long read = 0;
            foreach (var entry in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                string path;
                var deleted = false;
                if (entry.StartsWith("? ", StringComparison.Ordinal)) path = entry[2..];
                else if (entry.StartsWith("1 ", StringComparison.Ordinal) && entry.Split(' ', 9) is { Length: 9 } fields)
                {
                    // A submodule's own changes are not in this status.
                    if (fields[2] != "N...") return null;
                    path = fields[8];
                    deleted = fields[1].Contains('D');
                }
                else return null;   // unmerged, or a form not known here
                var file = new FileInfo(Path.Combine(root, path));
                if (file.LinkTarget is { } target) Add(hash, target);
                else if (file.Exists)
                {
                    if ((read += file.Length) > MaxChangedBytes) return null;
                    await using var stream = file.OpenRead();
                    hash.AppendData(await SHA256.HashDataAsync(stream, ct));
                }
                else if (!deleted) return null;   // gone since, or another repository's directory
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is CheckUnreadableException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The name of the notes of a run of <paramref name="tree"/> with these tiers and selection on this host.</summary>
    public static string Key(string tree, string repo, IEnumerable<string> tiers, IEnumerable<string> selection, Func<string, string?> environment)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, tree);
        Add(hash, Path.GetFullPath(repo));
        Add(hash, $"{Environment.MachineName} {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}");
        Add(hash, typeof(RunInputs).Module.ModuleVersionId.ToString());
        foreach (var tool in Tools) Add(hash, $"{tool}={Tool(tool, repo, environment("PATH"))}");
        // Hashed with the rest: a value is never written anywhere.
        foreach (var name in Variables) Add(hash, environment(name) is { } value ? $"{name}={value}" : name);
        foreach (var tier in tiers) Add(hash, "tier " + tier);
        foreach (var item in selection) Add(hash, "select " + item);
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..32];
    }

    // Which program a name starts: its real path, size and time; for dotnet, whose launcher stays when an SDK comes, also the
    // SDKs and runtimes beside it.
    private static string Tool(string name, string repo, string? path)
    {
        if (ProgramPath.Resolve(name, repo, path) is not { } program) return "";
        var file = new FileInfo(program);
        if (file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo real) file = real;
        var said = string.Create(CultureInfo.InvariantCulture, $"{file.FullName} {file.Length} {file.LastWriteTimeUtc.Ticks}");
        if (name != "dotnet") return said;
        var versions = new[] { "sdk", "shared/Microsoft.NETCore.App", "shared/Microsoft.AspNetCore.App" }
            .Select(d => Path.Combine(file.DirectoryName!, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.GetDirectories(d)).Order(StringComparer.Ordinal);
        return said + " " + string.Join(' ', versions);
    }

    // Each part with its length before it, so two lists of parts never read as one.
    private static void Add(IncrementalHash hash, string part)
    {
        var bytes = Encoding.UTF8.GetBytes(part);
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }
}
