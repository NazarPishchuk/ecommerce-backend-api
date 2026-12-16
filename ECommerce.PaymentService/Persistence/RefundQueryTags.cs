namespace ECommerce.PaymentService.Persistence;

/// <summary>
/// Query tags (SQL comments) of the refund commands. They do not change the
/// SQL semantics; they let diagnostics and tests recognize the commands.
/// </summary>
public static class RefundQueryTags
{
    /// <summary>Payment row lock taken before a refund is reserved.</summary>
    public const string LockPaymentForReservation = "Refund.LockPaymentForReservation";

    /// <summary>Payment row lock taken before a refund reaches a final status.</summary>
    public const string LockPaymentForCompletion = "Refund.LockPaymentForCompletion";

    /// <summary>Sum of the pending and succeeded refunds of a payment.</summary>
    public const string SumReserved = "Refund.SumReserved";
}
