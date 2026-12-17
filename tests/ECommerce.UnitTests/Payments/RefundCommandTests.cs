using System.Text;
using System.Text.Json;
using ECommerce.Contracts.Messaging;
using ECommerce.PaymentService.Domain;
using ECommerce.PaymentService.DTOs;
using ECommerce.PaymentService.Messaging;
using ECommerce.PaymentService.Services;

namespace ECommerce.UnitTests.Payments;

/// <summary>
/// The pure decisions of the <c>refund.requested</c> consumer: what happens
/// to a command for each refund service result, where an unclear attempt is
/// retried, which deliveries are valid, and how each queue is declared.
/// </summary>
public sealed class RefundCommandTests
{
    private static readonly IReadOnlyList<TimeSpan> Delays =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    private static RefundDto Refund(RefundStatus status) => new(
        Guid.NewGuid(), Guid.NewGuid(), 10m, "EUR", status, DateTimeOffset.UtcNow,
        status == RefundStatus.Pending ? null : DateTimeOffset.UtcNow,
        status == RefundStatus.Failed ? "Refund.Declined" : null);

    public static TheoryData<RefundRequestStatus, RefundStatus?, RefundCommandDisposition> Dispositions() => new()
    {
        { RefundRequestStatus.Created, RefundStatus.Succeeded, RefundCommandDisposition.Ack },
        { RefundRequestStatus.Created, RefundStatus.Failed, RefundCommandDisposition.Ack },
        { RefundRequestStatus.Created, RefundStatus.Pending, RefundCommandDisposition.Retry },
        { RefundRequestStatus.Existing, RefundStatus.Succeeded, RefundCommandDisposition.Ack },
        { RefundRequestStatus.Existing, RefundStatus.Failed, RefundCommandDisposition.Ack },
        { RefundRequestStatus.Existing, RefundStatus.Pending, RefundCommandDisposition.Retry },
        { RefundRequestStatus.PaymentNotFound, null, RefundCommandDisposition.DeadLetter },
        { RefundRequestStatus.ParametersMismatch, null, RefundCommandDisposition.DeadLetter },
        { RefundRequestStatus.PaymentNotRefundable, null, RefundCommandDisposition.DeadLetter },
        { RefundRequestStatus.CurrencyMismatch, null, RefundCommandDisposition.DeadLetter }
    };

    [Theory]
    [MemberData(nameof(Dispositions))]
    public void Disposition_FollowsTheStoredRefund(
        RefundRequestStatus status,
        RefundStatus? refundStatus,
        RefundCommandDisposition expected)
    {
        var result = new RefundRequestResult(status, refundStatus is null ? null : Refund(refundStatus.Value));

        Assert.Equal(expected, RefundRequestedHandler.DispositionFor(result));
    }

    [Fact]
    public void Disposition_OfACreatedResultWithoutRefund_IsAnError()
    {
        Assert.Throws<InvalidOperationException>(() =>
            RefundRequestedHandler.DispositionFor(new RefundRequestResult(RefundRequestStatus.Created, null)));
    }

    [Theory]
    [InlineData(null, "payments.refund-requests.retry.30s", 1)]
    [InlineData(0, "payments.refund-requests.retry.30s", 1)]
    [InlineData(1, "payments.refund-requests.retry.120s", 2)]
    [InlineData(2, "payments.refund-requests.retry.600s", 3)]
    public void Retry_UsesTheNextDelayQueue(int? retryCount, string queue, int nextCount)
    {
        var headers = retryCount is null
            ? null
            : new Dictionary<string, object?> { [RefundRetryPolicy.RetryCountHeader] = retryCount.Value };

        var step = Assert.IsType<RefundRetryStep.Delay>(RefundRetryPolicy.Next(headers, Delays));

        Assert.Equal(queue, step.QueueName);
        Assert.Equal(nextCount, step.RetryCount);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(int.MaxValue)]
    public void Retry_AfterTheLastDelay_DeadLetters(int retryCount)
    {
        var headers = new Dictionary<string, object?> { [RefundRetryPolicy.RetryCountHeader] = retryCount };

        Assert.IsType<RefundRetryStep.DeadLetter>(RefundRetryPolicy.Next(headers, Delays));
    }

    [Fact]
    public void Retry_AcceptsEveryIntegerHeaderType()
    {
        foreach (object value in new object[] { 1, 1L, (short)1, (byte)1 })
        {
            var headers = new Dictionary<string, object?> { [RefundRetryPolicy.RetryCountHeader] = value };

            var step = Assert.IsType<RefundRetryStep.Delay>(RefundRetryPolicy.Next(headers, Delays));
            Assert.Equal(2, step.RetryCount);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData("1")]
    [InlineData(1.0)]
    [InlineData(null)]
    public void Retry_WithAMalformedHeader_DeadLetters(object? value)
    {
        var headers = new Dictionary<string, object?> { [RefundRetryPolicy.RetryCountHeader] = value };

        Assert.IsType<RefundRetryStep.DeadLetter>(RefundRetryPolicy.Next(headers, Delays));
    }

    [Fact]
    public void Retry_WithALongHeaderBeyondInt_DeadLetters()
    {
        var headers = new Dictionary<string, object?>
        {
            [RefundRetryPolicy.RetryCountHeader] = (long)int.MaxValue + 1
        };

        Assert.IsType<RefundRetryStep.DeadLetter>(RefundRetryPolicy.Next(headers, Delays));
    }

    private static RefundRequested Command(
        Guid? messageId = null,
        decimal amount = 10m,
        string currency = "EUR") =>
        new(messageId ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 7, amount, currency, DateTime.UtcNow);

    private static bool Read(RefundRequested command, string? header = null, string? type = nameof(RefundRequested)) =>
        RefundRequestEnvelope.TryRead(
            header ?? command.MessageId.ToString(),
            type,
            JsonSerializer.SerializeToUtf8Bytes(command),
            out _,
            out _);

    [Fact]
    public void Envelope_ValidCommand_IsRead()
    {
        var command = Command();

        Assert.True(RefundRequestEnvelope.TryRead(
            command.MessageId.ToString(),
            nameof(RefundRequested),
            JsonSerializer.SerializeToUtf8Bytes(command),
            out var read,
            out var error));

        Assert.Equal(command, read);
        Assert.Null(error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("RefundSucceeded")]
    [InlineData("refundrequested")]
    public void Envelope_WithAnotherType_IsRejected(string? type)
    {
        Assert.False(Read(Command(), type: type));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Envelope_WithAnInvalidMessageIdHeader_IsRejected(string header)
    {
        Assert.False(Read(Command(), header: header));
    }

    [Fact]
    public void Envelope_WhoseHeaderDiffersFromThePayload_IsRejected()
    {
        Assert.False(Read(Command(), header: Guid.NewGuid().ToString()));
    }

    [Fact]
    public void Envelope_WithEmptyIdsOrOrder_IsRejected()
    {
        Assert.False(Read(Command() with { RefundId = Guid.Empty }));
        Assert.False(Read(Command() with { PaymentId = Guid.Empty }));
        Assert.False(Read(Command() with { OrderId = 0 }));
        Assert.False(Read(Command() with { OrderId = -3 }));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("0.001")]
    [InlineData("10.555")]
    [InlineData("1000000000")]
    [InlineData("999999999.991")]
    public void Envelope_WithAnInvalidAmount_IsRejected(string amount)
    {
        Assert.False(Read(Command(amount: decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture))));
    }

    [Theory]
    [InlineData("0.01")]
    [InlineData("10.5")]
    [InlineData("10.500")]
    [InlineData("999999999.99")]
    public void Envelope_WithAValidAmount_IsRead(string amount)
    {
        Assert.True(Read(Command(amount: decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("EU")]
    [InlineData("EURO")]
    [InlineData("E1R")]
    public void Envelope_WithAnInvalidCurrency_IsRejected(string currency)
    {
        Assert.False(Read(Command(currency: currency)));
    }

    [Fact]
    public void Envelope_WithLowerCaseCurrency_IsRead()
    {
        Assert.True(Read(Command(currency: "eur")));
    }

    [Theory]
    [InlineData("""{"MessageId":"{id}","RefundId":"{r}","PaymentId":"{p}","OrderId":7,"Amount":10,"Currency":"EUR","RequestedAtUtc":"2026-12-17T10:00:00"}""")]
    [InlineData("""{"MessageId":"{id}","RefundId":"{r}","PaymentId":"{p}","OrderId":7,"Amount":10,"Currency":"EUR","RequestedAtUtc":"2026-12-17T10:00:00+02:00"}""")]
    [InlineData("""{"MessageId":"{id}","RefundId":"{r}","PaymentId":"{p}","OrderId":7,"Amount":10,"Currency":"EUR"}""")]
    [InlineData("""{"MessageId":"{id}","RefundId":"{r}","PaymentId":"{p}","OrderId":7,"Amount":"ten","Currency":"EUR","RequestedAtUtc":"2026-12-17T10:00:00Z"}""")]
    [InlineData("""{"MessageId":"{id}",""")]
    [InlineData("null")]
    public void Envelope_WithAnInvalidPayload_IsRejected(string template)
    {
        var id = Guid.NewGuid();
        var json = template
            .Replace("{id}", id.ToString())
            .Replace("{r}", Guid.NewGuid().ToString())
            .Replace("{p}", Guid.NewGuid().ToString());

        Assert.False(RefundRequestEnvelope.TryRead(
            id.ToString(), nameof(RefundRequested), Encoding.UTF8.GetBytes(json), out var read, out var error));
        Assert.Null(read);
        Assert.NotNull(error);
    }

    [Fact]
    public void Topology_MainQueue_DeadLettersReliablyToTheDlq()
    {
        var arguments = RefundRequestQueueTopology.MainQueueArguments();

        Assert.Equal("quorum", arguments["x-queue-type"]);
        Assert.Equal("payments.refund-requests.dead-letter", arguments["x-dead-letter-exchange"]);
        Assert.Equal("payments.refund-requests.rejected", arguments["x-dead-letter-routing-key"]);
        Assert.Equal("at-least-once", arguments["x-dead-letter-strategy"]);
        Assert.Equal("reject-publish", arguments["x-overflow"]);
        Assert.False(arguments.ContainsKey("x-message-ttl"));
    }

    [Theory]
    [InlineData(30, 30_000L)]
    [InlineData(120, 120_000L)]
    [InlineData(600, 600_000L)]
    public void Topology_RetryQueue_ReturnsToTheMainQueueWithTheCommandRoutingKey(int seconds, long ttl)
    {
        var arguments = RefundRequestQueueTopology.RetryQueueArguments(TimeSpan.FromSeconds(seconds));

        Assert.Equal("quorum", arguments["x-queue-type"]);
        Assert.Equal(ttl, arguments["x-message-ttl"]);
        Assert.Equal("payments.refund-requests.requeue", arguments["x-dead-letter-exchange"]);
        Assert.Equal(MessageRoutingKeys.RefundRequested, arguments["x-dead-letter-routing-key"]);
        Assert.Equal("at-least-once", arguments["x-dead-letter-strategy"]);
        Assert.Equal("reject-publish", arguments["x-overflow"]);
        Assert.Equal($"payments.refund-requests.retry.{seconds}s",
            RefundRequestQueueTopology.RetryQueueName(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Topology_Dlq_IsADurableQuorumQueueWithoutExpiryOrFurtherDeadLettering()
    {
        var arguments = RefundRequestQueueTopology.DeadLetterQueueArguments();

        Assert.Equal("quorum", arguments["x-queue-type"]);
        Assert.False(arguments.ContainsKey("x-message-ttl"));
        Assert.False(arguments.ContainsKey("x-max-length"));
        Assert.False(arguments.ContainsKey("x-dead-letter-exchange"));
    }

    [Fact]
    public void Options_DefaultTo30Seconds2And10Minutes_AndA30SecondProviderTimeout()
    {
        var options = new RefundRequestsOptions();

        Assert.Equal(Delays, options.RetryDelays);
        Assert.Equal(TimeSpan.FromSeconds(30), options.ProviderCallTimeout);
        Assert.True(options.IsValid());
    }

    [Theory]
    [InlineData(new[] { 0 })]
    [InlineData(new[] { -5 })]
    [InlineData(new[] { 5, 5 })]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 })]
    public void Options_WithInvalidDelays_AreInvalid(int[] seconds)
    {
        Assert.False(new RefundRequestsOptions { RetryDelaysSeconds = seconds }.IsValid());
    }

    [Fact]
    public void Options_WithConfiguredDelays_UseThem()
    {
        var options = new RefundRequestsOptions { RetryDelaysSeconds = [1, 2, 3] };

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)], options.RetryDelays);
        Assert.True(options.IsValid());
    }
}
