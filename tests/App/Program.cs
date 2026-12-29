using Demo;
var app = WebApplication.Create();
var orders = app.MapGroup("/api").MapGroup("/v1");
orders.MapGet("/orders/{id}", (int id, IService service) => service.Find(id));
app.MapPost("/approve", Approve);
app.Run();

static int Approve(int value)
{
    if (value >= 10) return Rules.Accept(value);
    return 0;
}
