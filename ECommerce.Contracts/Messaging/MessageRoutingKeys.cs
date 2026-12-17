namespace ECommerce.Contracts.Messaging;

public class MessageRoutingKeys
{
    public const string EmailConfirmationRequested =
        "email.confirmation.requested";

    public const string DeadLetterRoutingKey =
        "email.confirmation.failed";

    public const string PaymentSucceeded =
        "payment.succeeded";

    public const string PaymentFailed =
        "payment.failed";

    public const string RefundRequested =
        "refund.requested";

    public const string RefundSucceeded =
        "refund.succeeded";

    public const string RefundFailed =
        "refund.failed";
}
