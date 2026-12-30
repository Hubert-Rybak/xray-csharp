using Checkout;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CheckoutTests;

public class OrderTests
{
    [Theory]
    [InlineData(120, true)]
    [InlineData(600, false)]
    [InlineData(0, false)]
    public async Task Order_is_valid(int value, bool expected)
    {
        var services = new ServiceCollection();
        services.AddCheckout().AddAdapters();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var checkout = scope.ServiceProvider.GetRequiredService<ICheckout>();
        Assert.Equal(expected, await checkout.PlaceAsync(new Order(value, true)));
    }
}
