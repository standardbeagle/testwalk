using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using Worktrack.Testing;
using Testwalk.Tests;

namespace Testwalk.Tests;

/// <summary>
/// The .NET adapter's clients share one handler for its pooled connections, and a handler's cookie
/// container is the handler's: a session cookie one test received was sent by every client after it.
/// <see cref="ClientCookies"/>, compiled here from the adapter's own
/// source, keeps a container per client in front of the shared handler.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class ClientCookiesTests
{
    /// <summary>
    /// <c>/sign-in?as=x</c> sets <c>session=x</c>, by a 302 as a sign-in does; <c>/whoami</c>
    /// answers the <c>Cookie</c> header the request carried.
    /// </summary>
    private static async Task<WebApplication> Serve()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        var app = builder.Build();
        app.MapGet("/sign-in", ctx =>
        {
            ctx.Response.Cookies.Append("session", ctx.Request.Query["as"].ToString());
            ctx.Response.Redirect("/whoami");
            return Task.CompletedTask;
        });
        app.MapGet("/whoami", ctx => ctx.Response.WriteAsync(ctx.Request.Headers.Cookie.ToString()));
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task Two_clients_over_one_shared_handler_never_see_each_other_s_cookies()
    {
        var app = await Serve();
        using var shared = new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false };
        try
        {
            var address = Support.BoundAddress(app);
            using var alice = new HttpClient(new ClientCookies(shared), disposeHandler: false) { BaseAddress = address };
            using var bob = new HttpClient(new ClientCookies(shared), disposeHandler: false) { BaseAddress = address };

            using (var signedIn = await alice.GetAsync("/sign-in?as=alice"))
                Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);

            Assert.Equal("session=alice", await alice.GetStringAsync("/whoami"));
            Assert.Equal("", await bob.GetStringAsync("/whoami"));

            (await bob.GetAsync("/sign-in?as=bob")).Dispose();

            Assert.Equal("session=bob", await bob.GetStringAsync("/whoami"));
            Assert.Equal("session=alice", await alice.GetStringAsync("/whoami"));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    // The adapter's AppClient cannot compile here (its RouteTimer names xUnit v3's TestContext), so
    // its composition is read from the source init ships: ClientCookies per client, over a handler
    // that keeps no cookies and follows no redirects.
    [Fact]
    public void The_shipped_AppClient_gives_each_client_its_own_cookies_over_a_handler_keeping_none()
    {
        var source = File.ReadAllText(RepoFiles.FullPath("src/Testwalk.Core/Engine/Adapters/dotnet/AppClient.cs"));

        Assert.Contains("new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }", source);
        Assert.Contains("new(new ClientCookies(Handler.Value), disposeHandler: false)", source);
    }
}
