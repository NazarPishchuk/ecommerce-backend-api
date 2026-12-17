namespace ECommerce.PaymentService.Messaging;

/// <summary>Where a <c>refund.requested</c> command goes after an unclear attempt.</summary>
public abstract record RefundRetryStep
{
    /// <summary>Publish a copy to <see cref="QueueName"/> with <see cref="RetryCount"/>.</summary>
    public sealed record Delay(string QueueName, int RetryCount) : RefundRetryStep;

    /// <summary>No retry left, or the retry header is unreadable.</summary>
    public sealed record DeadLetter(string Reason) : RefundRetryStep;
}

public static class RefundRetryPolicy
{
    /// <summary>Number of retries already made; absent on the first delivery.</summary>
    public const string RetryCountHeader = "x-retry-count";

    public static RefundRetryStep Next(
        IDictionary<string, object?>? headers,
        IReadOnlyList<TimeSpan> retryDelays)
    {
        if (!TryGetRetryCount(headers, out var retryCount))
            return new RefundRetryStep.DeadLetter("The retry count header is malformed.");

        if (retryCount >= retryDelays.Count)
            return new RefundRetryStep.DeadLetter($"All {retryDelays.Count} retries were used.");

        return new RefundRetryStep.Delay(
            RefundRequestQueueTopology.RetryQueueName(retryDelays[retryCount]),
            retryCount + 1);
    }

    public static bool TryGetRetryCount(
        IDictionary<string, object?>? headers,
        out int retryCount)
    {
        retryCount = 0;

        if (headers is null || !headers.TryGetValue(RetryCountHeader, out var value))
            return true;

        long? number = value switch
        {
            int i => i,
            long l => l,
            short s => s,
            byte b => b,
            _ => null
        };

        if (number is null or < 0 or > int.MaxValue)
            return false;

        retryCount = (int)number.Value;
        return true;
    }
}
