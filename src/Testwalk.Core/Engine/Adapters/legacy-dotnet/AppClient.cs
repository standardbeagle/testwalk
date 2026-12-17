// Worktrack.Testing {{worktrack-version}} sha256:{{content-sha256}}: written by `worktrack test init dotnet`; refresh it with init, never edit it.
namespace Worktrack.Testing;

/// <summary>Clients for the warm server, every request timed into a route record.</summary>
public static class AppClient
{
    // One handler for the process, so tests share pooled connections and a route's time is the
    // server's, not a TCP connect each test would otherwise pay on its first request. It keeps no
    // cookies, so no test is sent another's session, and follows no redirects, so a cookie a
    // redirect's response sets reaches the client's own container.
    private static readonly Lazy<RouteTimer> Handler =
        new(() => new RouteTimer(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }));

    /// <summary>
    /// A new <see cref="HttpClient"/> on <c>WORKTRACK_TEST_APP_URL</c> through the shared
    /// <see cref="RouteTimer"/>. Its headers and its cookies are its own (set a bearer per test; a
    /// session cookie the app sets is sent by this client only). A redirect is answered as it came:
    /// the test follows its <c>Location</c>. Disposing it leaves the shared handler open.
    /// </summary>
    public static HttpClient Create() => new(new ClientCookies(Handler.Value), disposeHandler: false) { BaseAddress = TestServices.AppUrl };
}
