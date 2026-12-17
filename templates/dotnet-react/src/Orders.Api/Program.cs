using Orders.Api;

var app = OrdersApp.Build(WebApplication.CreateBuilder(args));
app.Run();
