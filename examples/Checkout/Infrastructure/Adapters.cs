using Microsoft.Extensions.DependencyInjection;

namespace Checkout;

public sealed class CardPayment : IPayment
{
    public async Task<bool> AuthorizeAsync(int total)
    {
        await Task.Yield();
        return total < 500;
    }
}

public sealed class BankTransfer : IPayment
{
    public Task<bool> AuthorizeAsync(int total) => Task.FromResult(total > 0);
}

public sealed class MemoryStore<T> : IStore<T>
{
    private readonly List<T> saved = [];
    public Task SaveAsync(T value)
    {
        saved.Add(value);
        return Task.CompletedTask;
    }
}

public sealed class MemberRule : IDiscountRule
{
    public int Discount(Order order) => order.Member ? 10 : 0;
}

public sealed class VolumeRule : IDiscountRule
{
    public int Discount(Order order) => order.Total >= 200 ? 20 : 0;
}

public static class Receipts
{
    public static void Record(Order order)
    {
        Console.WriteLine("Receipt created");
    }
}

public static class InfrastructureExtensions
{
    public static IServiceCollection AddAdapters(this IServiceCollection services)
    {
        services.AddKeyedTransient<IPayment, CardPayment>("card");
        services.AddKeyedTransient<IPayment, BankTransfer>("bank");
        services.AddSingleton(typeof(IStore<>), typeof(MemoryStore<>));
        services.AddTransient<IDiscountRule, MemberRule>();
        services.AddTransient<IDiscountRule, VolumeRule>();
        services.AddSingleton<Action<Order>>(Receipts.Record);
        return services;
    }
}
