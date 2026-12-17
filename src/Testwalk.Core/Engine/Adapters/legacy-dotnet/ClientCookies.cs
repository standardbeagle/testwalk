// Worktrack.Testing {{worktrack-version}} sha256:{{content-sha256}}: written by `worktrack test init dotnet`; refresh it with init, never edit it.
using System.Net;

namespace Worktrack.Testing;

/// <summary>
/// One client's cookies, kept in front of a handler clients share. A handler's own cookie
/// container is the handler's, so a handler shared for its pooled connections would send a session
/// cookie one test received on every other test's requests. This keeps a container per client:
/// the <c>Cookie</c> header goes out from it and every <c>Set-Cookie</c> of a response goes into it.
/// The shared handler must keep no cookies of its own (<c>UseCookies = false</c>) and follow no
/// redirects, since a cookie a redirect's response set would never reach this container. Disposing
/// this disposes the shared handler, so a client is made over it with <c>disposeHandler: false</c>.
/// </summary>
public sealed class ClientCookies(HttpMessageHandler shared) : DelegatingHandler(shared)
{
    private readonly CookieContainer _cookies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("a request with no URI");
        var header = _cookies.GetCookieHeader(uri);
        if (header.Length > 0) request.Headers.Add("Cookie", header);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (var cookie in cookies) _cookies.SetCookies(uri, cookie);
        return response;
    }
}
