using ECommerce.FakePaymentProvider.DTOs;
using ECommerce.FakePaymentProvider.Entities;
using ECommerce.FakePaymentProvider.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ECommerce.FakePaymentProvider.Pages;

public enum PayPageState
{
    Pending,
    Succeeded,
    Failed,

    /// <summary>The deadline has passed and no payment was made.</summary>
    Expired,

    /// <summary>The result is stored, but the merchant did not acknowledge it.</summary>
    NotDelivered
}

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class PayModel(
    IPaymentSessionService paymentSessionService,
    TimeProvider timeProvider,
    ILogger<PayModel> logger) : PageModel
{
    public GetPaymentSessionDto PaymentSession { get; private set; } = null!;

    public PayPageState State { get; private set; }

    /// <summary>Whole minutes left to pay; 0 in the last minute.</summary>
    public int MinutesLeft { get; private set; }

    /// <summary>The customer chose another result than the stored one.</summary>
    public bool HasConflict { get; private set; }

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

                SessionCompletionResult.Conflict =>
                    await ShowConflictAsync(id, cancellationToken),

                SessionCompletionResult.Completed
                    or SessionCompletionResult.AlreadyCompleted =>
                    await ReturnToMerchantAsync(id, cancellationToken),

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

    /// <summary>
    /// The result was delivered. The return URL is the one the merchant
    /// stored with the session; nothing about the result is added to it.
    /// </summary>
    private async Task<IActionResult> ReturnToMerchantAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        return PaymentSession.ReturnUrl is { } returnUrl
            ? Redirect(returnUrl)
            : RedirectToPage("/Pay", new { id });
    }

    private async Task<IActionResult> ShowConflictAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        HasConflict = true;

        Response.StatusCode = StatusCodes.Status409Conflict;

        return Page();
    }

    private async Task<IActionResult> ShowExpiredAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        State = PayPageState.Expired;

        Response.StatusCode = StatusCodes.Status409Conflict;

        return Page();
    }

    private async Task<IActionResult> ShowDeliveryErrorAsync(
        string id,
        CancellationToken cancellationToken)
    {
        if (!await LoadSessionAsync(id, cancellationToken))
            return NotFound();

        State = PayPageState.NotDelivered;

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

        var timeLeft = session.ExpiresAtUtc - timeProvider.GetUtcNow();

        MinutesLeft = Math.Max(0, (int)timeLeft.TotalMinutes);

        State = session.Status switch
        {
            FakePaymentStatus.Succeeded => PayPageState.Succeeded,
            FakePaymentStatus.Failed => PayPageState.Failed,
            _ when timeLeft <= TimeSpan.Zero => PayPageState.Expired,
            _ => PayPageState.Pending
        };

        return true;
    }
}
