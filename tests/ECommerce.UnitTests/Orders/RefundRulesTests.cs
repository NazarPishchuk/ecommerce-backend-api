using ECommerce.Application.Orders;
using ECommerce.Domain.Enums;

namespace ECommerce.UnitTests.Orders;

public sealed class RefundRulesTests
{
    public static TheoryData<SellerOrderRefundStatus, SellerOrderRefundStatus, bool> Transitions()
    {
        var allowed = new HashSet<(SellerOrderRefundStatus, SellerOrderRefundStatus)>
        {
            (SellerOrderRefundStatus.None, SellerOrderRefundStatus.Pending),
            (SellerOrderRefundStatus.Pending, SellerOrderRefundStatus.Succeeded),
            (SellerOrderRefundStatus.Pending, SellerOrderRefundStatus.Failed)
        };

        var data = new TheoryData<SellerOrderRefundStatus, SellerOrderRefundStatus, bool>();

        foreach (var from in Enum.GetValues<SellerOrderRefundStatus>())
        foreach (var to in Enum.GetValues<SellerOrderRefundStatus>())
            data.Add(from, to, allowed.Contains((from, to)));

        return data;
    }

    [Theory]
    [MemberData(nameof(Transitions))]
    public void Transition_IsAllowedOnlyForwardAndOnce(
        SellerOrderRefundStatus from,
        SellerOrderRefundStatus to,
        bool allowed)
    {
        Assert.Equal(allowed, RefundRules.CanTransition(from, to));
    }

    [Theory]
    [InlineData("100", "0", OrderPaymentStatus.Paid)]
    [InlineData("100", "0.01", OrderPaymentStatus.PartiallyRefunded)]
    [InlineData("100", "60", OrderPaymentStatus.PartiallyRefunded)]
    [InlineData("100", "99.99", OrderPaymentStatus.PartiallyRefunded)]
    [InlineData("100", "100", OrderPaymentStatus.Refunded)]
    [InlineData("100.00", "100.0", OrderPaymentStatus.Refunded)]
    public void PaymentStatus_FollowsTheSucceededRefunds(string paid, string refunded, OrderPaymentStatus expected)
    {
        Assert.Equal(expected, RefundRules.PaymentStatusFor(decimal.Parse(paid, System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(refunded, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void PaymentStatus_RefundingMoreThanPaid_IsAnInvariantViolation()
    {
        Assert.Throws<InvalidOperationException>(() => RefundRules.PaymentStatusFor(100m, 100.01m));
    }

    [Fact]
    public void PaymentStatus_WithANegativeRefundOrNoPayment_IsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundRules.PaymentStatusFor(100m, -0.01m));
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundRules.PaymentStatusFor(0m, 0m));
    }

    [Fact]
    public void Sellers_SeeAndActOnPaidOrdersOnly()
    {
        Assert.Equal(
            [OrderPaymentStatus.Paid, OrderPaymentStatus.PartiallyRefunded],
            RefundRules.SellerActionablePaymentStatuses);
        Assert.Equal(
            [OrderPaymentStatus.Paid, OrderPaymentStatus.PartiallyRefunded, OrderPaymentStatus.Refunded],
            RefundRules.SellerVisiblePaymentStatuses);
    }
}
