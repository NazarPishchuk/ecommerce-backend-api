using ECommerce.Application.Interfaces;
using ECommerce.Application.Payments;
using ECommerce.Application.Results;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;

namespace ECommerce.Application.Services;

/// <summary>
/// Starts or resumes the payment of an order.
/// The payment attempt id is generated and stored (Unpaid → PaymentPending)
/// before the payment service is called, so a retry after an unknown result
/// repeats the same attempt. The HTTP answer never changes the financial
/// state, except a terminal failure of the current attempt.
/// </summary>
public class OrderPaymentService(
    IOrderRepository orderRepository,
    IPaymentGateway paymentGateway,
    TimeProvider timeProvider) : IOrderPaymentService
{
    public async Task<Result<CreateOrderPaymentResult>> CreatePaymentAsync(
        int orderId,
        string userId,
        CancellationToken cancellationToken)
    {
        var attempt = await ResolvePaymentAttemptAsync(
            orderId,
            userId,
            cancellationToken);

        if (attempt.IsFailure)
        {
            return Result<CreateOrderPaymentResult>.Failure(attempt.Error!);
        }

        var (order, paymentAttemptId) = attempt.Value;

        var gatewayResult = await paymentGateway.CreatePaymentAsync(
            new PaymentGatewayRequest(
                paymentAttemptId,
                order.Id,
                order.TotalAmount,
                PaymentDefaults.Currency,
                order.ReservationExpiresAtUtc),
            cancellationToken);

        switch (gatewayResult)
        {
            case PaymentGatewayResult.Pending pending
                when pending.PaymentId == paymentAttemptId:
                return Result<CreateOrderPaymentResult>.Success(
                    new CreateOrderPaymentResult(
                        pending.PaymentId,
                        "Pending",
                        pending.PaymentUrl));

            case PaymentGatewayResult.AttemptSucceeded succeeded
                when succeeded.PaymentId == paymentAttemptId:
                return Failure(
                    "Payment.Completing",
                    ErrorType.Conflict,
                    "The payment has succeeded and is being confirmed. Check the order status shortly.");

            case PaymentGatewayResult.AttemptFailed failed
                when failed.PaymentId == paymentAttemptId:
                // Terminal for this attempt: release it with the same
                // conditional transition that handles payment.failed.
                await orderRepository.TryMarkPaymentAttemptFailedAsync(
                    order.Id,
                    paymentAttemptId,
                    cancellationToken);

                return Failure(
                    "Payment.AttemptFailed",
                    ErrorType.Conflict,
                    "The payment attempt has failed. You can start a new payment.");

            case PaymentGatewayResult.Expired:
                // The deadline passed while the request was in flight. The
                // attempt stays as it is; expiry handling cancels the order.
                return ReservationExpired();

            case PaymentGatewayResult.Rejected:
                return Failure(
                    "Payment.Rejected",
                    ErrorType.Failure,
                    "The payment service rejected the payment request.");

            default:
                return Failure(
                    "Payment.ResultUnknown",
                    ErrorType.Unavailable,
                    "The payment service is unavailable or its answer is unknown. Please try again.");
        }
    }

    private async Task<Result<(Order Order, Guid PaymentAttemptId)>> ResolvePaymentAttemptAsync(
        int orderId,
        string userId,
        CancellationToken cancellationToken)
    {
        // Two passes at most: if the claim loses a race, the order is
        // re-read and the attempt of the concurrent request is reused.
        for (var pass = 0; pass < 2; pass++)
        {
            var order = await orderRepository.GetByIdAndUserIdAsync(
                orderId,
                userId,
                cancellationToken);

            if (order is null)
            {
                return AttemptFailure(
                    "Order.NotFound",
                    ErrorType.NotFound,
                    "Order was not found.");
            }

            if (order.PaymentStatus is OrderPaymentStatus.Paid
                or OrderPaymentStatus.PartiallyRefunded
                or OrderPaymentStatus.Refunded)
            {
                return AttemptFailure(
                    "Order.AlreadyPaid",
                    ErrorType.Conflict,
                    "Order has already been paid.");
            }

            if (order.Status != OrderStatus.Pending)
            {
                return AttemptFailure(
                    "Order.PaymentNotAllowed",
                    ErrorType.Conflict,
                    "Only pending orders can be paid.");
            }

            var now = timeProvider.GetUtcNow();

            if (order.ReservationExpiresAtUtc <= now)
            {
                return Result<(Order, Guid)>.Failure(
                    ReservationExpiredError);
            }

            if (order.PaymentStatus == OrderPaymentStatus.PaymentPending)
            {
                return Result<(Order, Guid)>.Success(
                    (order, order.PaymentAttemptId!.Value));
            }

            var paymentAttemptId = Guid.NewGuid();

            var started = await orderRepository.TryStartPaymentAttemptAsync(
                order.Id,
                userId,
                paymentAttemptId,
                now,
                cancellationToken);

            if (started)
            {
                return Result<(Order, Guid)>.Success(
                    (order, paymentAttemptId));
            }
        }

        return AttemptFailure(
            "Order.PaymentConflict",
            ErrorType.Conflict,
            "The order changed while starting the payment. Please try again.");
    }

    private static readonly Error ReservationExpiredError = new(
        "Order.ReservationExpired",
        ErrorType.Conflict,
        "The reservation of this order has expired. It can no longer be paid.");

    private static Result<CreateOrderPaymentResult> ReservationExpired()
    {
        return Result<CreateOrderPaymentResult>.Failure(
            ReservationExpiredError);
    }

    private static Result<CreateOrderPaymentResult> Failure(
        string code,
        ErrorType type,
        string message)
    {
        return Result<CreateOrderPaymentResult>.Failure(
            new Error(code, type, message));
    }

    private static Result<(Order, Guid)> AttemptFailure(
        string code,
        ErrorType type,
        string message)
    {
        return Result<(Order, Guid)>.Failure(
            new Error(code, type, message));
    }
}
