namespace ECommerce.FakePaymentProvider.Entities;

public enum RefundRequestStatus
{
    /// <summary>The refund was decided now (succeeded or failed).</summary>
    Created,

    /// <summary>The refund with this id already exists with the same parameters.</summary>
    Existing,

    /// <summary>The provider holds no payment session with this id.</summary>
    PaymentNotFound,

    /// <summary>The refund id exists with another payment, amount or currency.</summary>
    ParametersMismatch
}

public sealed record RefundRequestOutcome(
    RefundRequestStatus Status,
    ProviderRefund? Refund);
