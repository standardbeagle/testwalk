using System.Collections.Concurrent;

namespace Orders.Api;

/// <summary>
/// The starter kit's product: purchase orders a customer drafts and a manager decides, behind HTTP. The caller names
/// itself in <c>X-Actor</c> and <c>X-Role</c> (a real app reads them from its session). Its rules are written apart from
/// models/order.kdl, so the model can catch the code disagreeing with the spec.
/// </summary>
public static class OrdersApp
{
    private sealed record Move(string Role, IReadOnlyDictionary<string, string> From);

    // The lifecycle: each verb, the role that takes it and the states it leaves from (R2-R5).
    private static readonly Dictionary<string, Move> Moves = new()
    {
        ["submit"] = new("customer", new Dictionary<string, string> { ["draft"] = "submitted" }),
        ["approve"] = new("manager", new Dictionary<string, string> { ["submitted"] = "approved" }),
        ["reject"] = new("manager", new Dictionary<string, string> { ["submitted"] = "rejected" }),
        ["revise"] = new("customer", new Dictionary<string, string> { ["rejected"] = "draft" }),
        ["cancel"] = new("customer", new Dictionary<string, string> { ["draft"] = "cancelled", ["rejected"] = "cancelled" }),
    };

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var app = builder.Build();
        var orders = new ConcurrentDictionary<int, string>();
        var next = 0;
        static string Role(HttpContext c) => c.Request.Headers["X-Role"].ToString();

        // R1: a customer drafts an order.
        app.MapPost("/orders", (HttpContext c) =>
        {
            if (Role(c) != "customer") return Results.Json(new { code = "forbidden" }, statusCode: 403);
            var id = Interlocked.Increment(ref next);
            orders[id] = "draft";
            return Results.Json(new { id, status = "draft" }, statusCode: 201);
        });

        // R2-R5: an action on an order, refused with forbidden (403) or invalid_transition (409).
        app.MapPost("/orders/{id:int}/{verb}", (int id, string verb, HttpContext c) =>
        {
            if (!orders.TryGetValue(id, out var status)) return Results.Json(new { code = "not_found" }, statusCode: 404);
            if (!Moves.TryGetValue(verb, out var move)) return Results.Json(new { code = "unknown_action" }, statusCode: 404);
            if (Role(c) != move.Role) return Results.Json(new { code = "forbidden" }, statusCode: 403);
            if (!move.From.TryGetValue(status, out var to)) return Results.Json(new { code = "invalid_transition" }, statusCode: 409);
            orders[id] = to;
            return Results.Json(new { id, status = to });
        });

        app.MapGet("/orders/{id:int}", (int id) =>
            orders.TryGetValue(id, out var status) ? Results.Json(new { id, status }) : Results.Json(new { code = "not_found" }, statusCode: 404));
        return app;
    }
}
