namespace ECommerce.PaymentService.Messaging;

/// <summary>
/// Settings of the <c>refund.requested</c> consumer. Each retry delay has its
/// own queue (named after the delay), so changing a delay never conflicts
/// with an existing queue declaration.
/// </summary>
public sealed class RefundRequestsOptions
{
    public const string SectionName = "RefundRequests";

    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10)
    ];

    /// <summary>
    /// Delays between attempts, in whole seconds. Empty means the defaults
    /// (30 s, 2 min, 10 min). After the last one the command is dead-lettered.
    /// </summary>
    public int[] RetryDelaysSeconds { get; set; } = [];

    /// <summary>
    /// Longest wait for one attempt (provider call included). A timeout is an
    /// unknown outcome: the refund stays pending and the command is retried.
    /// </summary>
    public TimeSpan ProviderCallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public IReadOnlyList<TimeSpan> RetryDelays =>
        RetryDelaysSeconds.Length == 0
            ? DefaultRetryDelays
            : RetryDelaysSeconds.Select(seconds => TimeSpan.FromSeconds(seconds)).ToArray();

    public bool IsValid() =>
        RetryDelays.Count is > 0 and <= 10 &&
        RetryDelays.All(delay => delay > TimeSpan.Zero && delay <= TimeSpan.FromDays(1)) &&
        RetryDelays.Distinct().Count() == RetryDelays.Count &&
        ProviderCallTimeout > TimeSpan.Zero;
}
