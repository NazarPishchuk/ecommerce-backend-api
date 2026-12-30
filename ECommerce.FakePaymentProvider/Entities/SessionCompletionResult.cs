namespace ECommerce.FakePaymentProvider.Entities;

public enum SessionCompletionResult
{
    Completed,
    AlreadyCompleted,
    NotFound,
    Conflict,

    /// <summary>
    /// A successful payment was attempted at or after the session deadline.
    /// The session was failed instead and the failure was reported.
    /// </summary>
    Expired
}

/// <summary>
/// The session is the committed terminal state to report to the merchant;
/// it is null when there is nothing to report (not found or conflict).
/// </summary>
public sealed record SessionCompletion(
    SessionCompletionResult Result,
    PaymentSession? Session);
