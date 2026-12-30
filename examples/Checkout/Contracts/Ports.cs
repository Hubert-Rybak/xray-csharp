namespace Checkout;

public record Order(int Total, bool Member);

public interface IPayment
{
    Task<bool> AuthorizeAsync(int total);
}

public interface IStore<T>
{
    Task SaveAsync(T value);
}

public interface IDiscountRule
{
    int Discount(Order order);
}

public interface ICheckout
{
    Task<bool> PlaceAsync(Order order);
}
