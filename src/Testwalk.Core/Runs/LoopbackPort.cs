using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Testwalk.Runs;

/// <summary>
/// The one picker of a loopback port that something else binds later: a process this one starts
/// (opencode's server, a project's warm server), a container's published port, a listener set up
/// after the pick. A port the kernel hands out is never picked: binding port 0 and letting it go
/// leaves a port that was free when probed and that any outgoing connection's source port or any
/// other <c>bind(0)</c> on the host can take before the late bind, which then dies with "address
/// already in use" (a review judged <c>tool_crashed</c> before its prompt on a host whose
/// ephemeral range is 4096 ports). The kernel never hands out a port outside its
/// ephemeral range, so the pick comes from there. Each pick of this process takes the next port
/// after the last one's, from a random start, so two picks of one process are never handed one
/// port; a port something listens on is passed over. A socket only bound, never listening, is not
/// seen: .NET sets SO_REUSEADDR on Unix, so the probe's bind shares the port with it. Two processes
/// walking the same ports can still meet, at about one in the number of candidates per pair.
/// </summary>
/// <remarks>
/// A listener that binds port 0 and serves on it for its whole life needs none of this: the port
/// is its own from the bind, and <c>ArchitectureTests</c> allowlists each such file.
/// </remarks>
public static class LoopbackPort
{
    private const int LowestUnprivileged = 1024;

    // Where IANA puts the dynamic ports (RFC 6335), and Windows and macOS hand them out from.
    private static readonly (int Low, int High) IanaDynamic = (49152, 65535);

    // The ports this host gives a connect() or a bind(0).
    private static readonly (int Low, int High) Ephemeral = EphemeralRange();

    private static readonly int Candidates = IPEndPoint.MaxPort - LowestUnprivileged + 1 - (Ephemeral.High - Ephemeral.Low + 1);

    private static int _cursor = RandomNumberGenerator.GetInt32(Candidates);

    /// <summary>The next free unprivileged loopback port outside the ephemeral range.</summary>
    public static int Pick()
    {
        for (var tried = 0; tried < Candidates; tried++)
        {
            var port = PortAt((int)((uint)Interlocked.Increment(ref _cursor) % (uint)Candidates));
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                continue;
            }
            return port;
        }
        throw new InvalidOperationException(
            $"no loopback port from {LowestUnprivileged} to {IPEndPoint.MaxPort} outside the ephemeral range {Ephemeral.Low}-{Ephemeral.High} is free");
    }

    /// <summary>The <paramref name="index"/>th unprivileged port, counting past the ephemeral range.</summary>
    private static int PortAt(int index)
    {
        var port = LowestUnprivileged + index;
        return port < Ephemeral.Low ? port : port + (Ephemeral.High - Ephemeral.Low + 1);
    }

    /// <summary>Linux says; the others use IANA's.</summary>
    private static (int Low, int High) EphemeralRange()
    {
        if (!OperatingSystem.IsLinux()) return IanaDynamic;
        var bounds = File.ReadAllText("/proc/sys/net/ipv4/ip_local_port_range")
            .Split((char[])['\t', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return (int.Parse(bounds[0], CultureInfo.InvariantCulture), int.Parse(bounds[1], CultureInfo.InvariantCulture));
    }
}
