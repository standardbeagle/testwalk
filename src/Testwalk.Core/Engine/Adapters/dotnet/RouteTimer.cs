// Testwalk.Testing {{testwalk-version}} sha256:{{content-sha256}}: written by `testwalk init dotnet`; refresh it with init, never edit it.
using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Testwalk.Testing;

/// <summary>
/// Appends one route record per request to the file <c>TESTWALK_TEST_ROUTES</c> names:
/// <c>{"test","method","path","ms"}</c>, the running test's display name (null outside a test, as
/// in a fixture's setup), the method, the path without its query and still raw (the runner turns
/// ids into <c>{id}</c>), and the milliseconds until the response's headers arrived. When the test
/// host answers with its query counts (the <c>x-testwalk-query-cost</c> header, one JSON object),
/// their fields join the record as they came: the runner reads them, this writes them.
/// </summary>
/// <remarks>
/// Each record is one <c>pwrite</c> on a descriptor opened with <c>O_APPEND</c>, which Linux appends
/// at the file's end whatever the offset, so parallel tests, and parallel test processes sharing
/// the file, never interleave or overwrite a line. .NET's own <c>FileMode.Append</c> opens without
/// <c>O_APPEND</c> and writes at an offset it tracks itself, which a second process overwrites.
/// </remarks>
public sealed partial class RouteTimer : DelegatingHandler
{
    private const string QueryCountsHeader = "x-testwalk-query-cost";

    // The header's name before testwalk's own: a test host written for it still reports its counts.
    private const string EarlierQueryCountsHeader = "x-worktrack-query-cost";

    private readonly SafeFileHandle _routes;

    /// <summary>For a pipeline that sets the inner handler itself (WebApplicationFactory's <c>CreateDefaultClient</c>).</summary>
    public RouteTimer()
    {
        _routes = OpenForAppend(TestServices.Routes);
    }

    public RouteTimer(HttpMessageHandler innerHandler) : base(innerHandler)
    {
        _routes = OpenForAppend(TestServices.Routes);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var test = TestContext.Current.Test?.TestDisplayName;
        var path = (request.RequestUri ?? throw new InvalidOperationException("a request with no URI")).AbsolutePath;
        var started = Stopwatch.GetTimestamp();
        var response = await base.SendAsync(request, cancellationToken);
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var counts = response.Headers.TryGetValues(QueryCountsHeader, out var values) ? values.Single()
            : response.Headers.TryGetValues(EarlierQueryCountsHeader, out var earlier) ? earlier.Single() : null;
        Append(test, request.Method.Method, path, ms, counts);
        return response;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _routes.Dispose();
        base.Dispose(disposing);
    }

    private void Append(string? test, string method, string path, double ms, string? counts)
    {
        var line = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(line))
        {
            json.WriteStartObject();
            json.WriteString("test", test);
            json.WriteString("method", method);
            json.WriteString("path", path);
            json.WriteNumber("ms", Math.Round(ms, 3));
            if (counts is not null)
            {
                using var fields = JsonDocument.Parse(counts);
                foreach (var field in fields.RootElement.EnumerateObject()) field.WriteTo(json);
            }
            json.WriteEndObject();
        }
        line.Write("\n"u8);
        RandomAccess.Write(_routes, line.WrittenSpan, fileOffset: 0);
    }

    // Linux's flags; the runner runs only on Linux (it reads /proc), so its tiers do too.
    private const int WriteOnly = 0x1, Create = 0x40, AppendAtEnd = 0x400, CloseOnExec = 0x80000;

    private static SafeFileHandle OpenForAppend(string path)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("RouteTimer appends with Linux's O_APPEND; `testwalk` runs its tiers on Linux");
        var fd = Open(path, WriteOnly | Create | AppendAtEnd | CloseOnExec, 420 /* 0644 */);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw new IOException($"cannot open {path} (TESTWALK_TEST_ROUTES) to append: {Marshal.GetPInvokeErrorMessage(errno)}");
        }
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags, int mode);
}
