using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Checkout;

[ApiController, Route("api/orders")]
public sealed class OrdersController(ICheckout checkout) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Submit(Order order)
    {
        if (!await checkout.PlaceAsync(order)) return BadRequest();
        return Ok();
    }
}

public static class Program
{
    // Exercise the real service container without opening a network listener.
    public static async Task Main(string[] args)
    {
        var services = new ServiceCollection();
        services.AddCheckout().AddAdapters();
        services.AddTransient<OrdersController>();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var api = scope.ServiceProvider.GetRequiredService<OrdersController>();
        string scenario = args.FirstOrDefault() ?? "all";
        if (scenario is not ("approved" or "declined" or "empty" or "all"))
            throw new ArgumentException("Expected approved, declined, empty or all");
        if ((scenario is "approved" or "all") && await api.Submit(new Order(120, true)) is not OkResult)
            throw new InvalidOperationException("The member order should succeed");
        if ((scenario is "declined" or "all") && await api.Submit(new Order(600, false)) is not BadRequestResult)
            throw new InvalidOperationException("The large order should be declined");
        if ((scenario is "empty" or "all") && await api.Submit(new Order(0, true)) is not BadRequestResult)
            throw new InvalidOperationException("An empty order should be declined");
        Console.WriteLine($"Checkout passed ({scenario})");
    }
}
