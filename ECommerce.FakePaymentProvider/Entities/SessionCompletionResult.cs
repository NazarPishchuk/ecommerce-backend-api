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
