namespace ECommerce.Infrastructure.Orders;

public sealed class ExpiredOrderCancellationOptions
{
    public const string SectionName = "Orders:ExpirationWorker";

    /// <summary>Pause between two cancellation cycles.</summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Orders read per page; a cycle reads pages until none is left.</summary>
    public int BatchSize { get; set; } = 100;
}
