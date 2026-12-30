using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ECommerce.FakePaymentProvider.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class PayModel(
    IPaymentSessionService paymentSessionService,
    ILogger<PayModel> logger) : PageModel
{
    public GetPaymentSessionDto PaymentSession { get; private set; } = null!;

    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        return Page();
    }

    public Task<IActionResult> OnPostSucceedAsync(
        string id,
        CancellationToken cancellationToken)
    {
        return CompleteAsync(id, true, cancellationToken);
    }

    public Task<IActionResult> OnPostFailAsync(
        string id,
        CancellationToken cancellationToken)
    {
        return CompleteAsync(id, false, cancellationToken);
    }

    public async Task<IActionResult> OnPostRetryWebhookAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        if (PaymentSession.Status == FakePaymentStatus.Pending)
            return BadRequest();

        var succeeded =
            PaymentSession.Status == FakePaymentStatus.Succeeded;

        return await CompleteAsync(id, succeeded, cancellationToken);
    }

    private async Task<IActionResult> CompleteAsync(
        string id,
        bool succeeded,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await paymentSessionService.CompleteSessionAsync(
                id,
                succeeded,
                cancellationToken);

            return result switch
            {
                SessionCompletionResult.NotFound => NotFound(),

                SessionCompletionResult.Conflict => StatusCode(
                    StatusCodes.Status409Conflict,
                    "Payment session already has a different result."),

                SessionCompletionResult.Completed
                    or SessionCompletionResult.AlreadyCompleted =>
                    RedirectToPage("/Pay", new { id }),

                SessionCompletionResult.Expired =>
                    await ShowExpiredAsync(id, cancellationToken),

                _ => throw new InvalidOperationException(
                    "Unknown session completion result.")
            };
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(
                exception,
                "Webhook delivery failed for session {SessionId}.",
                id);

            return await ShowDeliveryErrorAsync(id, cancellationToken);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                exception,
                "Webhook delivery timed out for session {SessionId}.",
                id);

            return await ShowDeliveryErrorAsync(id, cancellationToken);
        }
    }

    private async Task<IActionResult> ShowExpiredAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        ErrorMessage =
            "The payment session expired before the payment was made. " +
            "The payment was not accepted and the failure was reported.";

        Response.StatusCode = StatusCodes.Status409Conflict;

        return Page();
    }

    private async Task<IActionResult> ShowDeliveryErrorAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        ErrorMessage =
            "The simulation result was saved in the fake provider, " +
            "but no acknowledgment was received from PaymentService. " +
            "You can retry sending the result.";

        Response.StatusCode = StatusCodes.Status502BadGateway;

        return Page();
    }

    private async Task<bool> LoadSessionAsync(
        string id,
        CancellationToken cancellationToken)
    {
        var session = await paymentSessionService.GetSessionAsync(
            id,
            cancellationToken);

        if (session is null)
            return false;

        PaymentSession = session;

        return true;
    }
}
