namespace Demo;

public interface IService { int Find(int key); }

public sealed class Service : IService
{
    public int Find(int key) => Rules.Accept(key);
}

public static class Rules
{
    public static int Accept(string key) => 0;
    public static int Accept(int key) => key > 50 ? 50 : key;
    public static void Recurse() => Recurse();
}

[Route("api/[controller]")]
public class PaymentsController(IService service)
{
    [HttpGet("{id}")]
    public int Get(int id) => service.Find(id);

    [HttpPost("/pay")]
    public int Post(int sum) => Rules.Accept(sum);
}

public class Window
{
    public void Confirm_Click(object sender, EventArgs e) => Rules.Accept(23);
    [RelayCommand]
    private void Clear() { }
}

public sealed class Invoice
{
    private int total;
    public int Amount
    {
        get => total;
        set => total = Rules.Accept(value);
    }

    public bool IsLarge => Amount >= 50;
    public void Update(int next) => Amount = next;
    public int Category(int id) => id switch { 1 => 20, 2 => 45, _ => 0 };
}
