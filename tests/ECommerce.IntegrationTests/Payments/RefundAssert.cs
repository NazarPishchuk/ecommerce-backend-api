using ECommerce.Contracts.Payments;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.Services;

namespace ECommerce.IntegrationTests.Payments;

/// <summary>Assertions shared by the refund test classes.</summary>
public static class RefundAssert
{
    /// <summary>
    /// The request exceeded the refundable amount: it was stored as a final
    /// Failed refund (no provider call involved) and reported as created.
    /// </summary>
    public static void RefusedAsExceeding(RefundRequestResult result, decimal amount)
    {
        Assert.Equal(RefundRequestStatus.Created, result.Status);
        Assert.NotNull(result.Refund);
        Assert.Equal(RefundStatus.Failed, result.Refund.Status);
        Assert.Equal(RefundRejectionCodes.ExceedsRefundableAmount, result.Refund.FailureCode);
        Assert.Equal(amount, result.Refund.Amount);
        Assert.NotNull(result.Refund.CompletedAtUtc);
    }

    /// <summary>Exactly one <c>RefundFailed</c> event, matching the stored refund.</summary>
    public static async Task SingleFailedEventAsync(
        RefundTestDatabase db,
        Guid refundId,
        string failureCode)
    {
        var refund = await db.ReadRefundAsync(refundId);
        Assert.NotNull(refund);

        var outcome = Assert.Single(await db.ReadOutcomeEventsAsync(refundId));
        Assert.Null(outcome.Succeeded);
        Assert.NotNull(outcome.Failed);
        Assert.Equal(failureCode, outcome.Failed.FailureCode);
        Assert.Equal(refund.Amount, outcome.Failed.Amount);
        Assert.Equal(refund.PaymentId, outcome.Failed.PaymentId);
        Assert.Equal(outcome.Message.Id, outcome.PayloadMessageId);
        Assert.Equal("refund.failed", outcome.Message.RoutingKey);
        Assert.Null(outcome.Message.ProcessedAtUtc);
    }

    /// <summary>Exactly one <c>RefundSucceeded</c> event, matching the stored refund.</summary>
    public static async Task SingleSucceededEventAsync(RefundTestDatabase db, Guid refundId)
    {
        var refund = await db.ReadRefundAsync(refundId);
        Assert.NotNull(refund);

        var outcome = Assert.Single(await db.ReadOutcomeEventsAsync(refundId));
        Assert.Null(outcome.Failed);
        Assert.NotNull(outcome.Succeeded);
        Assert.Equal(refund.Amount, outcome.Succeeded.Amount);
        Assert.Equal(refund.PaymentId, outcome.Succeeded.PaymentId);
        Assert.Equal(refund.Currency, outcome.Succeeded.Currency);
        Assert.Equal(refund.CompletedAtUtc!.Value.UtcDateTime, outcome.Succeeded.CompletedAtUtc);
        Assert.Equal(outcome.Message.Id, outcome.PayloadMessageId);
        Assert.Equal("refund.succeeded", outcome.Message.RoutingKey);
    }
}
