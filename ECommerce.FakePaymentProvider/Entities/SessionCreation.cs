namespace ECommerce.FakePaymentProvider.Entities;

public enum SessionCreationStatus
{
    Created,

    /// <summary>The session with this payment id already exists unchanged.</summary>
    Existing,

    /// <summary>No session exists and the deadline has passed: none was created.</summary>
    Expired,

    /// <summary>The session exists with another amount, currency or deadline.</summary>
    ParametersMismatch
}

public sealed record SessionCreation(
    SessionCreationStatus Status,
    PaymentSession? Session);
