using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Orders.Api;
using Statewalk.Driver;

// The statewalk driver for models/order.kdl. Every binding goes through the API's routes, the product's public
// surface, with the caller's role in X-Role; none reads the store. Each reset starts a fresh server (fixture "empty-store").
return await DriverHost.RunAsync(new OrdersDriver());

sealed class OrdersDriver : IDriverHandler
{
    private WebApplication? _app;
    private HttpClient _http = null!;
    private readonly Dictionary<string, int> _ids = new(); // model instance -> the order's id

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "orders-dotnet", Adapters = ["api"] };

    public async Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (_app is not null) await _app.DisposeAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _app = OrdersApp.Build(builder);
        await _app.StartAsync(ct);
        _http = _app.GetTestClient();
        _ids.Clear();
        return DriverHost.Ok();
    }

    public async Task<Reply> PerformAsync(Request r, CancellationToken ct)
    {
        string path;
        if (r.Action == "draft") path = "/orders"; // R1: POST /orders
        else if (_ids.TryGetValue(r.Instance!, out var id)) path = $"/orders/{id}/{r.Action}"; // R2-R5: POST /orders/{id}/{verb}
        else return DriverHost.Refused("not_found");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-Actor", r.Actor);
        request.Headers.Add("X-Role", r.Role);
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (!response.IsSuccessStatusCode) return DriverHost.Refused(body.GetProperty("code").GetString()!);
        if (r.Action == "draft") _ids[r.Instance!] = body.GetProperty("id").GetInt32();
        return DriverHost.Done();
    }

    public async Task<Reply> ObserveAsync(Request r, CancellationToken ct)
    {
        if (!_ids.TryGetValue(r.Instance!, out var id)) return DriverHost.Ok("None");
        var order = await _http.GetFromJsonAsync<JsonElement>($"/orders/{id}", ct); // GET /orders/{id}: its status
        var status = order.GetProperty("status").GetString()!;
        return DriverHost.Ok(char.ToUpperInvariant(status[0]) + status[1..]);
    }

    public async Task ShutdownAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
