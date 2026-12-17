using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Orders.Api;

namespace Orders.Tests;

public sealed class OrdersTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _app = OrdersApp.Build(builder);
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task<HttpResponseMessage> Post(string path, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-Role", role);
        return await _http.SendAsync(request);
    }

    [Fact]
    public async Task A_draft_is_submitted_then_approved()
    {
        var created = await (await Post("/orders", "customer")).Content.ReadFromJsonAsync<Order>();
        Assert.Equal(HttpStatusCode.OK, (await Post($"/orders/{created!.Id}/submit", "customer")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post($"/orders/{created.Id}/approve", "manager")).StatusCode);
        Assert.Equal("approved", (await _http.GetFromJsonAsync<Order>($"/orders/{created.Id}"))!.Status);
    }

    [Fact]
    public async Task A_submitted_order_cannot_be_cancelled()
    {
        var created = await (await Post("/orders", "customer")).Content.ReadFromJsonAsync<Order>();
        await Post($"/orders/{created!.Id}/submit", "customer");
        Assert.Equal(HttpStatusCode.Conflict, (await Post($"/orders/{created.Id}/cancel", "customer")).StatusCode);
    }

    private sealed record Order(int Id, string Status);
}
