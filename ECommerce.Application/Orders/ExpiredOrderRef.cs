using ECommerce.Domain.Enums;

namespace ECommerce.Application.Orders;

/// <summary>
/// An expired order found for cancellation; also the position of a page
/// (orders are visited by deadline, then id).
/// </summary>
public sealed record ExpiredOrderRef(
    int OrderId,
    DateTimeOffset ReservationExpiresAtUtc);

/// <summary>State of an order right after its expiry cancellation.</summary>
public sealed record ExpiredOrderCancellation(
    int OrderId,
    DateTimeOffset ReservationExpiresAtUtc,
    OrderPaymentStatus PaymentStatus,
    Guid? PaymentAttemptId);
