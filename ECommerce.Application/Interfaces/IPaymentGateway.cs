using ECommerce.Application.Payments;

namespace ECommerce.Application.Interfaces;

public interface IPaymentGateway
{
    /// <summary>
    /// Creates the payment attempt <see cref="PaymentGatewayRequest.PaymentId"/>
    /// or returns its current state. Safe to repeat with the same request.
    /// Never throws for transport errors; they are returned as
    /// <see cref="PaymentGatewayResult.TransportFailure"/>.
    /// </summary>
    Task<PaymentGatewayResult> CreatePaymentAsync(
        PaymentGatewayRequest request,
        CancellationToken cancellationToken);
}
