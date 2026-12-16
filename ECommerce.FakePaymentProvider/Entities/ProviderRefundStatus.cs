namespace ECommerce.FakePaymentProvider.Entities;

/// <summary>
/// The fake provider decides a refund synchronously: it is stored only in a
/// terminal state.
/// </summary>
public enum ProviderRefundStatus
{
    Succeeded,
    Failed
}
