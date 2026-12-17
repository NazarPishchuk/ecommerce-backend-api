using ECommerce.Application.Interfaces;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.IntegrationTests.Infrastructure;
using ECommerce.IntegrationTests.Payments;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// Rejecting a paid seller order: in one local transaction the seller order
/// is rejected with a new refund id, its stock is returned once and the
/// <c>refund.requested</c> command is written to the outbox. Every test
/// asserts the final database state.
/// </summary>
public sealed class SellerOrderRejectTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const int Stock = 10;

    private Task SetPaymentStatusAsync(int orderId, OrderPaymentStatus status) =>
        Host.QueryAsync(db => db.Orders
            .Where(order => order.Id == orderId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(order => order.PaymentStatus, status)));

    [Fact]
    public async Task Reject_PaidSellerOrder_ReturnsStock_AndRequestsTheRefundInTheOutbox()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 6, 4);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);

        var result = await Host.RejectAsync(a.Id, a.SellerId);

        Assert.True(result.IsSuccess);

        var rejected = await Host.GetSellerOrderAsync(a.Id);
        Assert.Equal(SellerOrderStatus.Rejected, rejected.Status);
        Assert.Equal(SellerOrderRefundStatus.Pending, rejected.RefundStatus);
        Assert.NotNull(rejected.RefundId);
        Assert.Null(rejected.RefundedAtUtc);

        Assert.Equal(Stock, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Equal(Stock - 4, await Host.GetProductQuantityAsync(b.ProductId));
        Assert.Equal([a.ProductId], Host.StockFaults.IncreasedProducts);

        var (message, command) = Assert.Single(await Host.GetRefundRequestsAsync(order.OrderId));
        Assert.Equal(nameof(RefundRequested), message.Type);
        Assert.Equal(MessageRoutingKeys.RefundRequested, message.RoutingKey);
        Assert.Null(message.ProcessedAtUtc);
        Assert.Equal(message.Id, command.MessageId);
        Assert.Equal(rejected.RefundId, command.RefundId);
        Assert.Equal(order.PaymentId, command.PaymentId);
        Assert.Equal(order.OrderId, command.OrderId);
        Assert.Equal(60m, command.Amount);
        Assert.Equal("EUR", command.Currency);
        Assert.Equal(DateTimeKind.Utc, command.RequestedAtUtc.Kind);

        // The money comes back only with the refund outcome.
        var stored = await Host.GetOrderAsync(order.OrderId);
        Assert.Equal(OrderPaymentStatus.Paid, stored.PaymentStatus);
        Assert.Equal(OrderStatus.Processing, stored.Status);
        Assert.Equal(order.PaymentId, stored.PaymentId);

        var other = await Host.GetSellerOrderAsync(b.Id);
        Assert.Equal(SellerOrderStatus.Pending, other.Status);
        Assert.Equal(SellerOrderRefundStatus.None, other.RefundStatus);
        Assert.True((await Host.ConfirmAsync(b.Id, b.SellerId)).IsSuccess);
    }

    [Fact]
    public async Task RefundAmount_IsThePricePaid_NotTheCurrentProductPrice()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 3);
        var a = order.SellerOrders[0];
        await Host.QueryAsync(db => db.Products
            .Where(product => product.Id == a.ProductId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(product => product.Price, 99.99m)));

        Assert.True((await Host.RejectAsync(a.Id, a.SellerId)).IsSuccess);

        var (_, command) = Assert.Single(await Host.GetRefundRequestsAsync(order.OrderId));
        Assert.Equal(30m, command.Amount);
    }

    [Fact]
    public async Task RejectingAllSellerOrders_RejectsTheOrder_WithOneRefundEach()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 7, 3);

        foreach (var sellerOrder in order.SellerOrders)
            Assert.True((await Host.RejectAsync(sellerOrder.Id, sellerOrder.SellerId)).IsSuccess);

        var stored = await Host.GetOrderAsync(order.OrderId);
        Assert.Equal(OrderStatus.Rejected, stored.Status);
        Assert.Equal(OrderPaymentStatus.Paid, stored.PaymentStatus);

        var requests = await Host.GetRefundRequestsAsync(order.OrderId);
        Assert.Equal(2, requests.Count);
        Assert.Equal(2, requests.Select(request => request.Command.RefundId).Distinct().Count());
        Assert.Equal(order.Total, requests.Sum(request => request.Command.Amount));
        foreach (var sellerOrder in order.SellerOrders)
            Assert.Equal(Stock, await Host.GetProductQuantityAsync(sellerOrder.ProductId));
    }

    [Fact]
    public async Task SecondReject_IsAConflict_AndChangesNothing()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5);
        var a = order.SellerOrders[0];
        await Host.RejectAsync(a.Id, a.SellerId);
        var first = await Host.GetSellerOrderAsync(a.Id);

        var second = await Host.RejectAsync(a.Id, a.SellerId);

        Assert.Equal("SellerOrder.Conflict", second.Error!.Code);
        Assert.Equal(first.RefundId, (await Host.GetSellerOrderAsync(a.Id)).RefundId);
        Assert.Equal(Stock, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Single(await Host.GetRefundRequestsAsync(order.OrderId));
    }

    [Fact]
    public async Task BannedSeller_CannotReject_OrConfirm()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5, 2);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);
        await Host.SetSellerBannedAsync(a.SellerId, true);
        await Host.SetSellerBannedAsync(b.SellerId, true);

        var reject = await Host.RejectAsync(a.Id, a.SellerId);
        var confirm = await Host.ConfirmAsync(b.Id, b.SellerId);

        Assert.Equal("SellerOrder.Conflict", reject.Error!.Code);
        Assert.Equal("SellerOrder.Conflict", confirm.Error!.Code);
        Assert.Equal(SellerOrderStatus.Pending, (await Host.GetSellerOrderAsync(a.Id)).Status);
        Assert.Equal(SellerOrderStatus.Pending, (await Host.GetSellerOrderAsync(b.Id)).Status);
        Assert.Null((await Host.GetSellerOrderAsync(a.Id)).RefundId);
        Assert.Equal(Stock - 5, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Empty(await Host.GetRefundRequestsAsync(order.OrderId));
    }

    [Fact]
    public async Task OtherSeller_GetsNotFound_AndNothingChanges()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5, 2);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);

        Assert.Equal("SellerOrder.NotFound", (await Host.RejectAsync(a.Id, b.SellerId)).Error!.Code);
        Assert.Equal("SellerOrder.NotFound", (await Host.ConfirmAsync(a.Id, b.SellerId)).Error!.Code);

        Assert.Equal(SellerOrderStatus.Pending, (await Host.GetSellerOrderAsync(a.Id)).Status);
        Assert.Empty(await Host.GetRefundRequestsAsync(order.OrderId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterAPartialRefund_TheOtherSellerCanStillActOnTheirOrder(bool reject)
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 6, 4);
        var (a, b) = (order.SellerOrders[0], order.SellerOrders[1]);
        await Host.RejectAsync(a.Id, a.SellerId);
        await SetPaymentStatusAsync(order.OrderId, OrderPaymentStatus.PartiallyRefunded);

        var result = reject
            ? await Host.RejectAsync(b.Id, b.SellerId)
            : await Host.ConfirmAsync(b.Id, b.SellerId);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(
            reject ? SellerOrderStatus.Rejected : SellerOrderStatus.Confirmed,
            (await Host.GetSellerOrderAsync(b.Id)).Status);
        Assert.Equal(reject ? 2 : 1, (await Host.GetRefundRequestsAsync(order.OrderId)).Count);
        Assert.Equal(OrderPaymentStatus.PartiallyRefunded, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
    }

    [Fact]
    public async Task Reject_WhenTheStockReturnFails_RollsEverythingBack()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5);
        var a = order.SellerOrders[0];
        Host.StockFaults.FailStockReturnOf(a.ProductId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Host.RejectAsync(a.Id, a.SellerId));

        var sellerOrder = await Host.GetSellerOrderAsync(a.Id);
        Assert.Equal(SellerOrderStatus.Pending, sellerOrder.Status);
        Assert.Equal(SellerOrderRefundStatus.None, sellerOrder.RefundStatus);
        Assert.Null(sellerOrder.RefundId);
        Assert.Equal(Stock - 5, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Empty(await Host.GetRefundRequestsAsync(order.OrderId));
        Assert.Equal(OrderStatus.Pending, (await Host.GetOrderAsync(order.OrderId)).Status);
    }

    [Fact]
    public async Task Reject_WhenTheOutboxInsertFails_RollsEverythingBack()
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5);
        var a = order.SellerOrders[0];
        Host.Gate.FailNext(SqlCommandGate.OutboxInsert, new InvalidOperationException("Database unavailable."));

        await Assert.ThrowsAnyAsync<Exception>(() => Host.RejectAsync(a.Id, a.SellerId));

        var sellerOrder = await Host.GetSellerOrderAsync(a.Id);
        Assert.Equal(SellerOrderStatus.Pending, sellerOrder.Status);
        Assert.Null(sellerOrder.RefundId);
        Assert.Equal(Stock - 5, await Host.GetProductQuantityAsync(a.ProductId));
        Assert.Empty(await Host.GetRefundRequestsAsync(order.OrderId));

        // Nothing was half-done: the seller can reject again.
        Assert.True((await Host.RejectAsync(a.Id, a.SellerId)).IsSuccess);
        Assert.Single(await Host.GetRefundRequestsAsync(order.OrderId));
        Assert.Equal(Stock, await Host.GetProductQuantityAsync(a.ProductId));
    }

    [Theory]
    [InlineData(OrderPaymentStatus.PartiallyRefunded)]
    [InlineData(OrderPaymentStatus.Refunded)]
    public async Task DuplicatePaymentSucceeded_AfterARefund_IsAlreadyProcessed(OrderPaymentStatus status)
    {
        var order = await Host.CreatePaidOrderAsync(Stock, 5);
        var paidAt = (await Host.GetOrderAsync(order.OrderId)).PaidAtUtc!.Value.UtcDateTime;
        await SetPaymentStatusAsync(order.OrderId, status);

        var duplicate = await Host.PublishAsync(
            ApiTestHost.Succeeded(order.OrderId, order.PaymentId, order.Total, paidAt));

        Assert.Equal(PaymentEventHandlingResult.AlreadyProcessed, duplicate);
        Assert.Equal(status, (await Host.GetOrderAsync(order.OrderId)).PaymentStatus);
    }
}
