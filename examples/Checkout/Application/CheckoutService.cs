using Microsoft.Extensions.DependencyInjection;

namespace Checkout;

public sealed class CheckoutService(
    [FromKeyedServices("card")] IPayment payment,
    IStore<Order> store,
    IEnumerable<IDiscountRule> rules,
    Action<Order> onSaved) : ICheckout
{
    public async Task<bool> PlaceAsync(Order order)
    {
        if (order.Total <= 0) return false;
        int total = order.Total;
        foreach (var rule in rules)
        {
            total -= rule.Discount(order);
        }
        if (!await payment.AuthorizeAsync(total)) return false;
        await store.SaveAsync(order);
        onSaved(order);
        return true;
    }
}

public static class ApplicationExtensions
{
    public static IServiceCollection AddCheckout(this IServiceCollection services)
    {
        services.AddScoped<ICheckout, CheckoutService>();
        return services;
    }
}
