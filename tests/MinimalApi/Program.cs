// Exercise real ASP.NET RequestDelegates concurrently, without a network listener.
var builder = WebApplication.CreateBuilder();
builder.Services.AddSingleton<IRules, Rules>();
await using var app = builder.Build();
app.MapGet("/eligible", (int id, IRules rules) => rules.Accept(id + 10));
app.MapGet("/pending", async (int id, IRules rules) =>
{
    await Task.Yield();
    if (rules.Accept(id - 10)) return "eligible";
    return "pending";
});

var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).ToArray();
if (routes.Length != 2) throw new Exception("Expected two routes");
await Task.WhenAll(routes.SelectMany(endpoint => new[] { -1, 1 }.Select(async id =>
{
    var context = new DefaultHttpContext { RequestServices = app.Services };
    context.Request.QueryString = new QueryString("?id=" + id);
    context.Response.Body = new MemoryStream();
    await endpoint.RequestDelegate!(context);
    if (context.Response.StatusCode != 200 || context.Response.Body.Length == 0) throw new Exception("Request failed");
})));

interface IRules
{
    bool Accept(int id);
}

sealed class Rules : IRules
{
    public bool Accept(int id)
    {
        if (id > 0) return Positive();
        return Negative();
    }

    public static IEnumerable<int> Deferred()
    {
        yield return 7;
    }

    private static bool Positive() => true;
    private static bool Negative() => false;
}
