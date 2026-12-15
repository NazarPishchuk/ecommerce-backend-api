namespace ECommerce.Infrastructure.Messaging.Payments;

public enum PaymentEventHandlingResult
{
    /// <summary>The event changed the order. Acknowledge.</summary>
    Processed,

    /// <summary>
    /// The message, or the same payment outcome under another message id,
    /// was already applied. Acknowledge without side effects.
    /// </summary>
    AlreadyProcessed,

    /// <summary>
    /// A payment.failed event for an attempt that is no longer current.
    /// Recorded in the inbox and acknowledged; the order is not changed.
    /// </summary>
    StaleIgnored,

    /// <summary>
    /// A payment.succeeded event that does not match the current attempt,
    /// amount, currency or an active order. Not applied; dead-lettered for
    /// manual handling (refund/compensation comes in a later stage).
    /// </summary>
    UnexpectedPaymentSucceeded,

    InvalidPayload,
    OrderNotFound,
    Conflict
}
