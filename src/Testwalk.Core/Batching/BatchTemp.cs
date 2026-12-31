using System.Globalization;
using System.Text;
using Testwalk.Engine;
using Testwalk.Reports;

namespace Testwalk.Batching;

/// <summary>
/// The temporary directories of a run's batches, in one directory of the run's own right under testwalk's temporary directory
/// (<c>/tmp/tw-k3j9x2ab/1</c>): a socket's path, which a .NET named pipe is too, holds about a hundred bytes, and the run's reports
/// lie too deep for one. Where even that leaves no room (<see cref="TooLong"/>), it is <c>/tmp</c>'s. The ledger names the run's
/// directory before it is made, so that the teardown removes it, or a reap after a kill. On Windows, whose pipes are no files,
/// a batch keeps its temporary directory in its own directory.
/// </summary>
public sealed class BatchTemp
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>The longest path a socket can have: <c>sun_path</c> less its closing zero.</summary>
    private static readonly int SocketPath = OperatingSystem.IsLinux() ? 107 : 103;

    /// <summary>What a batch must have room for: <c>/CoreFxPipe_</c> and 40 characters more.</summary>
    private const int SocketName = 1 + 11 + 40;

    /// <summary><c>/tw-</c> and 8 characters, then <c>/</c> and a batch's number of up to 4 digits.</summary>
    private const int BatchName = 12 + 5;

    private readonly RunLedger _ledger;
    private readonly string _parent;
    private readonly Lock _gate = new();
    private string? _root;
    private int _last;

    public BatchTemp(RunLedger ledger)
    {
        _ledger = ledger;
        _parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (OperatingSystem.IsWindows()) return;
        var (length, most) = (Encoding.UTF8.GetByteCount(_parent), SocketPath - SocketName - BatchName);
        if (length <= most) return;
        TooLong = $"TMPDIR {_parent} is {length} bytes long and may be at most {most} for a test to open a socket in its batch's directory, so the batches' temporary directories are in /tmp";
        _parent = "/tmp";
    }

    /// <summary>That testwalk's own temporary directory is too long, with both lengths, and what is used instead; null when it is not.</summary>
    public string? TooLong { get; }

    /// <summary>Makes the next batch's temporary directory, which only the user can read; null on Windows.</summary>
    public string? Next()
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            lock (_gate)
            {
                if (_root is null)
                {
                    string root;
                    do root = Path.Combine(_parent, "tw-" + Path.GetRandomFileName()[..8]);
                    while (Path.Exists(root));
                    _ledger.Add(new LedgerDirectory(root));
                    Directory.CreateDirectory(root, OwnerOnly);
                    _root = root;
                }
            }
            var temp = Path.Combine(_root, Interlocked.Increment(ref _last).ToString(CultureInfo.InvariantCulture));
            Make(temp);
            return temp;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CheckUnreadableException($"cannot make a batch's temporary directory in {_parent}: {e.Message}");
        }
    }

    /// <summary>Makes <paramref name="temp"/>, unless it is there.</summary>
    internal static void Make(string temp)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(temp);
        else Directory.CreateDirectory(temp, OwnerOnly);
    }
}
