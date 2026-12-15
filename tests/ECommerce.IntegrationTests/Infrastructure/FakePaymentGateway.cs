using System.Collections.Concurrent;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Payments;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// Simulates PaymentService answers and records every request it receives.
/// </summary>
public sealed class FakePaymentGateway : IPaymentGateway
{
    private ConcurrentQueue<PaymentGatewayRequest> _requests = new();

    public Func<PaymentGatewayRequest, Task<PaymentGatewayResult>> Responder { get; set; } =
        DefaultResponder;

    public IReadOnlyList<PaymentGatewayRequest> Requests => _requests.ToList();

    public static string PaymentUrlFor(Guid paymentId) =>
        $"https://pay.test/{paymentId:N}";

    public void Reset()
    {
        _requests = new ConcurrentQueue<PaymentGatewayRequest>();
        Responder = DefaultResponder;
    }

    private static Task<PaymentGatewayResult> DefaultResponder(
        PaymentGatewayRequest request)
    {
        return Task.FromResult<PaymentGatewayResult>(
            new PaymentGatewayResult.Pending(
                request.PaymentId,
                PaymentUrlFor(request.PaymentId)));
    }

    public Task<PaymentGatewayResult> CreatePaymentAsync(
        PaymentGatewayRequest request,
        CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);

        return Responder(request);
    }

    public void RespondWith(PaymentGatewayResult result)
    {
        Responder = _ => Task.FromResult(result);
    }

    public void RespondWith(Func<PaymentGatewayRequest, PaymentGatewayResult> respond)
    {
        Responder = request => Task.FromResult(respond(request));
    }
}
