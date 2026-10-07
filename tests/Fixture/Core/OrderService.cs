namespace Core;

public interface IOrderRepository
{
    decimal Total(int id);
}

public class OrderService
{
    private readonly IOrderRepository _repository;

    public OrderService(IOrderRepository repository) => _repository = repository;

    // Cyclomatic complexity 6: 1 + if + if + && + two non-discard switch arms.
    public string Classify(int id)
    {
        var total = _repository.Total(id);
        if (total < 0)
            throw new ArgumentOutOfRangeException(nameof(id));
        if (total > 1000 && id > 0)
            return "large";
        return total switch
        {
            0 => "empty",
            < 100 => "small",
            _ => "medium",
        };
    }
}
