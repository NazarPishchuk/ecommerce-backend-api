using System.Globalization;
using AutoMapper;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Common;
using ECommerce.Application.DTOs.Orders.Admin;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.DTOs.Orders.Seller;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Orders;
using ECommerce.Application.Payments;
using ECommerce.Application.Results;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;

namespace ECommerce.Application.Services;

public class OrderService(
    ICartRepository cartRepository,
    ISellerProfileRepository sellerProfileRepository,
    IUnitOfWork unitOfWork,
    IProductRepository productRepository,
    IOrderRepository orderRepository,
    IOutboxWriter outboxWriter,
    IMapper mapper,
    TimeProvider timeProvider,
    OrderReservationOptions reservationOptions,
    IAdminUserDataReader userDataReader) : IOrderService
{
    public async Task<Result<GetOrderDto>> CheckoutAsync(
        string userId,
        CancellationToken cancellationToken)
    {

        // cart retrieval 
        var cart = await cartRepository.GetByUserIdWithItemsAsync(
            userId,
            cancellationToken);

        if (cart is null)
        {
            throw new InvalidOperationException(
                $"Cart was not found for user '{userId}'.");
        }

        // chechking if cart
        // is not empty
        if (cart.CartItems.Count == 0)
        {
            return Result<GetOrderDto>.Failure(new Error(
                "Order.EmptyCart",
                ErrorType.Validation,
                "Cart has no items."));
        }

        //checking the products availability 
        foreach (var item in cart.CartItems)
        {
            var product = item.Product;

            if (item.Product is null
                || !item.Product.IsActive
                || item.Product.IsBlocked
                || item.Product.SellerProfileId is null)
            {
                return Result<GetOrderDto>.Failure(new Error(
                    "CartItem.Unavailable",
                    ErrorType.Conflict,
                    "Product is not available."));
            }

            if (product.Quantity < item.Quantity)
            {
                return Result<GetOrderDto>.Failure(new Error(
                    "Order.InsufficientStock",
                    ErrorType.Conflict,
                    $"There is not enough stock for product '{product.Name}'."));
            }
        }

        //grouping cart items by sellers
        var sellerGroups = cart.CartItems
            .GroupBy(x => x.Product.SellerProfileId!.Value)
            .ToList();

        //creating the main order
        var now = timeProvider.GetUtcNow();

        var order = new Order
        {
            UserId = userId,
            Status = OrderStatus.Pending,
            PaymentStatus = OrderPaymentStatus.Unpaid,
            CreatedAt = now,
            ReservationExpiresAtUtc = now + reservationOptions.Ttl,
            TotalAmount = 0,
        };

        decimal totalAmount = 0;

        foreach (var sellerGroup in sellerGroups)
        {
            var sellerProfileId = sellerGroup.Key;

            var sellerProfile =
                await sellerProfileRepository.GetPublicByIdAsync(
                    sellerProfileId,
                    cancellationToken);

            if (sellerProfile is null)
            {
                return Result<GetOrderDto>.Failure(new Error(
                    "Order.SellerUnavailable",
                    ErrorType.Conflict,
                    "One of the sellers is currently unavailable."));
            }

            var sellerOrder = new SellerOrder
            {
                SellerProfileId = sellerProfile.Id,
                StoreName = sellerProfile.StoreName,
                Status = SellerOrderStatus.Pending,
                Order = order
            };

            foreach (var cartItem in sellerGroup)
            {
                var product = cartItem.Product;

                var orderItem = new OrderItem
                {
                    ProductId = product.Id,
                    ProductName = product.Name,
                    UnitPrice = product.Price,
                    Quantity = cartItem.Quantity,
                    SellerOrder = sellerOrder
                };

                sellerOrder.OrderItems.Add(orderItem);

                totalAmount += product.Price * cartItem.Quantity;
            }

            order.SellerOrders.Add(sellerOrder);
        }

        order.TotalAmount = totalAmount;

        await using var transaction =
               await unitOfWork.BeginTransactionAsync(
                   cancellationToken);

        var cartConsumed = await cartRepository.TryConsumeItemsAsync(
            cart.Id,
            cart.CartItems.ToList(),
            cancellationToken);

        if (!cartConsumed)
        {
            return Result<GetOrderDto>.Failure(new Error(
                "Order.CheckoutConflict",
                ErrorType.Conflict,
                "Cart changed during checkout. Please refresh it and try again."));
        }

        // Same product order as when stock is returned, so that transactions
        // sharing several products lock them in the same order.
        foreach (var cartItem in cart.CartItems.OrderBy(item => item.ProductId))
        {
            var stockUpdated =
                await productRepository.TryDecreaseStockAsync(
                    cartItem.ProductId,
                    cartItem.Quantity,
                    cancellationToken);

            if (!stockUpdated)
            {
                return Result<GetOrderDto>.Failure(new Error(
                "Order.CheckoutConflict",
                ErrorType.Conflict,
                "One or more products changed during checkout. " +
                "Please refresh your cart and try again."));
            }
        }

        orderRepository.Add(order);

        await unitOfWork.SaveChangesAsync(
            cancellationToken);

        await transaction.CommitAsync(
            cancellationToken);

        return await GetMineByIdAsync(
            order.Id,
            userId,
            cancellationToken);
    }

    public async Task<Result<PagedResult<GetOrderListDto>>> GetMineAsync(
        string userId,
        PageQuery query,
        CancellationToken cancellationToken)
    {
        var page = PageRequest.Create(query.Page, query.PageSize);

        if (page.IsFailure)
        {
            return Result<PagedResult<GetOrderListDto>>.Failure(page.Error!);
        }

        var orders = await orderRepository.GetByUserIdAsync(
            userId,
            page.Value!,
            cancellationToken);

        return Result<PagedResult<GetOrderListDto>>.Success(orders);
    }

    public async Task<Result<GetOrderDto>> GetMineByIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        var order = await orderRepository.GetByIdAndUserIdAsync(
            id,
            userId,
            cancellationToken);

        if (order is null)
        {
            return Result<GetOrderDto>.Failure(new Error(
                "Order.NotFound",
                ErrorType.NotFound,
                "Order with this id was not found."));
        }

        var dto = mapper.Map<GetOrderDto>(order);

        return Result<GetOrderDto>.Success(dto);
    }

    public async Task<Result> CancelAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        var order = await orderRepository.GetByIdAndUserIdAsync(
            id,
            userId,
            cancellationToken);

        if (order is null)
        {
            return Result.Failure(new Error(
                "Order.NotFound",
                ErrorType.NotFound,
                "Order with this id was not found."));
        }

        var cancelNotAllowed = new Error(
            "Order.CancelNotAllowed",
            ErrorType.Conflict,
            "Only pending orders that are not paid and have no payment in progress can be cancelled.");

        if (order.Status != OrderStatus.Pending ||
            order.PaymentStatus != OrderPaymentStatus.Unpaid)
        {
            return Result.Failure(cancelNotAllowed);
        }

        var outcome = await CancelReservedOrderAsync(
            order,
            () => orderRepository.TryCancelOrderAsync(
                id,
                userId,
                cancellationToken),
            cancellationToken);

        return outcome switch
        {
            CancelOutcome.Cancelled => Result.Success(),

            CancelOutcome.SellerOrderNotPending => Result.Failure(
                SellerOrderNotPendingError),

            _ => Result.Failure(cancelNotAllowed)
        };
    }

    public Task<IReadOnlyList<ExpiredOrderRef>> GetExpiredOrdersPageAsync(
        DateTimeOffset now,
        ExpiredOrderRef? after,
        int take,
        CancellationToken cancellationToken)
    {
        return orderRepository.GetExpiredOrdersPageAsync(
            now,
            now - reservationOptions.PaymentPendingGracePeriod,
            after,
            take,
            cancellationToken);
    }

    public async Task<Result<ExpiredOrderCancellation>> CancelExpiredAsync(
        int orderId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var order = await orderRepository.GetByIdAsync(
            orderId,
            cancellationToken);

        if (order is null)
        {
            return Result<ExpiredOrderCancellation>.Failure(new Error(
                "Order.NotFound",
                ErrorType.NotFound,
                "Order with this id was not found."));
        }

        // Unpaid and PaymentPending orders are both cancelled; the payment
        // status and the current attempt are kept, so a late payment event
        // can still be matched to the attempt.
        var outcome = await CancelReservedOrderAsync(
            order,
            () => orderRepository.TryCancelExpiredOrderAsync(
                orderId,
                now,
                now - reservationOptions.PaymentPendingGracePeriod,
                cancellationToken),
            cancellationToken);

        if (outcome == CancelOutcome.SellerOrderNotPending)
        {
            return Result<ExpiredOrderCancellation>.Failure(
                SellerOrderNotPendingError);
        }

        if (outcome != CancelOutcome.Cancelled)
        {
            return Result<ExpiredOrderCancellation>.Failure(new Error(
                "Order.CancelNotAllowed",
                ErrorType.Conflict,
                "The order is no longer pending, not expired yet or already paid."));
        }

        var cancelled = await orderRepository.GetByIdAsync(
            orderId,
            cancellationToken);

        return Result<ExpiredOrderCancellation>.Success(
            new ExpiredOrderCancellation(
                orderId,
                order.ReservationExpiresAtUtc,
                cancelled?.PaymentStatus ?? order.PaymentStatus,
                cancelled?.PaymentAttemptId ?? order.PaymentAttemptId));
    }

    private enum CancelOutcome
    {
        Cancelled,
        OrderNotCancellable,
        SellerOrderNotPending
    }

    private static readonly Error SellerOrderNotPendingError = new(
        "SellerOrder.Conflict",
        ErrorType.Conflict,
        "At least one seller order is no longer pending.");

    /// <summary>
    /// Cancels a reserved order in one transaction: the conditional update
    /// of the order row (<paramref name="tryCancelOrder"/>) comes first and
    /// locks the row until commit, so a concurrent payment start, payment
    /// event or second cancel waits and then no longer matches. Only the
    /// winner cancels the seller orders and returns the stock, once. Stock
    /// is returned per product in ascending id order. Leaving without
    /// commit rolls everything back.
    /// </summary>
    private async Task<CancelOutcome> CancelReservedOrderAsync(
        Order order,
        Func<Task<bool>> tryCancelOrder,
        CancellationToken cancellationToken)
    {
        await using var transaction = await unitOfWork.BeginTransactionAsync(
            cancellationToken);

        if (!await tryCancelOrder())
        {
            return CancelOutcome.OrderNotCancellable;
        }

        if (!await orderRepository.TryCancelSellerOrdersAsync(
                order.Id,
                cancellationToken))
        {
            return CancelOutcome.SellerOrderNotPending;
        }

        var stockToReturn = order.SellerOrders
            .SelectMany(sellerOrder => sellerOrder.OrderItems)
            .GroupBy(item => item.ProductId)
            .OrderBy(group => group.Key);

        foreach (var product in stockToReturn)
        {
            await productRepository.IncreaseStockAsync(
                product.Key,
                product.Sum(item => item.Quantity),
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return CancelOutcome.Cancelled;
    }

    public async Task<Result<PagedResult<GetSellerOrderListDto>>> GetMineSellerOrdersAsync(
        string userId,
        PageQuery query,
        CancellationToken cancellationToken)
    {
        var page = PageRequest.Create(query.Page, query.PageSize);

        if (page.IsFailure)
        {
            return Result<PagedResult<GetSellerOrderListDto>>.Failure(page.Error!);
        }

        var sellerOrders =
            await orderRepository.GetSellerOrdersByUserIdAsync(
                userId,
                page.Value!,
                cancellationToken);

        return Result<PagedResult<GetSellerOrderListDto>>.Success(sellerOrders);
    }

    public async Task<Result<GetSellerOrderDetailsDto>> GetMineSellerOrderByIdAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        var sellerOrder =
            await orderRepository.GetSellerOrderByIdAndUserIdAsync(
                id,
                userId,
                cancellationToken);

        if (sellerOrder is null)
        {
            return Result<GetSellerOrderDetailsDto>.Failure(new Error(
                "SellerOrder.NotFound",
                ErrorType.NotFound,
                "Seller order with this id was not found."));
        }

        var dto = mapper.Map<GetSellerOrderDetailsDto>(
            sellerOrder);

        return Result<GetSellerOrderDetailsDto>.Success(dto);
    }

    private static readonly Error SellerOrderNotFoundError = new(
        "SellerOrder.NotFound",
        ErrorType.NotFound,
        "Seller order with this id was not found.");

    private static readonly Error SellerOrderConflictError = new(
        "SellerOrder.Conflict",
        ErrorType.Conflict,
        "Seller order is no longer pending.");

    /// <summary>
    /// Confirms a pending seller order of a paid (or partially refunded)
    /// order. The order row is locked first, as in every transaction that
    /// changes its seller orders, so sibling confirmations and rejections
    /// run one after another; the conditional update decides.
    /// </summary>
    public async Task<Result> ConfirmSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        var sellerOrder =
            await orderRepository.GetSellerOrderByIdAndUserIdAsync(
                id,
                userId,
                cancellationToken);

        if (sellerOrder is null)
            return Result.Failure(SellerOrderNotFoundError);

        if (sellerOrder.Status != SellerOrderStatus.Pending)
            return Result.Failure(SellerOrderConflictError);

        await using var transaction =
            await unitOfWork.BeginTransactionAsync(
                cancellationToken);

        await orderRepository.LockOrderAsync(
            sellerOrder.OrderId,
            cancellationToken);

        var confirmed =
            await orderRepository.TryConfirmSellerOrderAsync(
                id,
                userId,
                cancellationToken);

        if (!confirmed)
            return Result.Failure(SellerOrderConflictError);

        await orderRepository.RecalculateOrderStatusAsync(
            sellerOrder.OrderId,
            cancellationToken);

        await transaction.CommitAsync(
            cancellationToken);

        return Result.Success();
    }

    /// <summary>
    /// Rejects a pending seller order of a paid (or partially refunded)
    /// order and requests its refund, in one local transaction: lock the
    /// order row; reject with a new refund id (conditional update, so only
    /// one rejection wins); return the stock once, per product in ascending
    /// id order; write the <see cref="RefundRequested"/> command to the
    /// outbox; recalculate the order status. Nothing is sent before commit:
    /// the outbox publishes the command afterwards.
    /// </summary>
    public async Task<Result> RejectSellerOrderAsync(
        int id,
        string userId,
        CancellationToken cancellationToken)
    {
        var sellerOrder =
            await orderRepository.GetSellerOrderByIdAndUserIdAsync(
                id,
                userId,
                cancellationToken);

        if (sellerOrder is null)
            return Result.Failure(SellerOrderNotFoundError);

        if (sellerOrder.Status != SellerOrderStatus.Pending)
            return Result.Failure(SellerOrderConflictError);

        await using var transaction =
            await unitOfWork.BeginTransactionAsync(
                cancellationToken);

        var order = await orderRepository.LockOrderAsync(
            sellerOrder.OrderId,
            cancellationToken);

        var refundId = Guid.NewGuid();

        if (order?.PaymentId is not { } paymentId ||
            !await orderRepository.TryRejectSellerOrderAsync(
                id,
                userId,
                refundId,
                cancellationToken))
        {
            return Result.Failure(SellerOrderConflictError);
        }

        var stockToReturn = sellerOrder.OrderItems
            .GroupBy(item => item.ProductId)
            .OrderBy(group => group.Key);

        foreach (var product in stockToReturn)
        {
            await productRepository.IncreaseStockAsync(
                product.Key,
                product.Sum(item => item.Quantity),
                cancellationToken);
        }

        // The amount paid for this seller order: the price snapshot of its items.
        var amount = sellerOrder.OrderItems.Sum(item => item.UnitPrice * item.Quantity);
        var messageId = Guid.NewGuid();

        outboxWriter.Add(
            messageId,
            new RefundRequested(
                messageId,
                refundId,
                paymentId,
                order.Id,
                amount,
                PaymentDefaults.Currency,
                timeProvider.GetUtcNow().UtcDateTime),
            MessageRoutingKeys.RefundRequested);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        await orderRepository.RecalculateOrderStatusAsync(
            sellerOrder.OrderId,
            cancellationToken);

        await transaction.CommitAsync(
            cancellationToken);

        return Result.Success();
    }

    public async Task<Result<PagedResult<GetAdminOrderListDto>>> GetAllForAdminAsync(
        GetAdminOrdersQuery query,
        CancellationToken cancellationToken)
    {
        var page = PageRequest.Create(query.Page, query.PageSize);

        if (page.IsFailure)
        {
            return Result<PagedResult<GetAdminOrderListDto>>.Failure(page.Error!);
        }

        var filter = CreateAdminFilter(query);

        if (filter.IsFailure)
        {
            return Result<PagedResult<GetAdminOrderListDto>>.Failure(filter.Error!);
        }

        var orders = await orderRepository.GetAllAsync(
            filter.Value!,
            page.Value!,
            cancellationToken);

        var customers = await userDataReader.GetByUserIdsAsync(
            orders.Items.Select(order => order.UserId),
            cancellationToken);

        foreach (var order in orders.Items)
        {
            var customer = customers[order.UserId];

            order.CustomerEmail = customer.Email;
            order.CustomerFirstName = customer.FirstName;
            order.CustomerLastName = customer.LastName;
        }

        return Result<PagedResult<GetAdminOrderListDto>>.Success(orders);
    }

    private static Result<AdminOrderFilter> CreateAdminFilter(GetAdminOrdersQuery query)
    {
        static Result<AdminOrderFilter> Invalid(string code, string message) =>
            Result<AdminOrderFilter>.Failure(
                new Error(code, ErrorType.Validation, message));

        OrderStatus? status = null;

        if (query.Status is not null)
        {
            if (!EnumNames.TryParse<OrderStatus>(query.Status, out var parsed))
            {
                return Invalid(
                    "Orders.InvalidStatus",
                    $"Status must be one of: {EnumNames.List<OrderStatus>()}.");
            }

            status = parsed;
        }

        OrderPaymentStatus? paymentStatus = null;

        if (query.PaymentStatus is not null)
        {
            if (!EnumNames.TryParse<OrderPaymentStatus>(query.PaymentStatus, out var parsed))
            {
                return Invalid(
                    "Orders.InvalidPaymentStatus",
                    $"Payment status must be one of: {EnumNames.List<OrderPaymentStatus>()}.");
            }

            paymentStatus = parsed;
        }

        var search = string.IsNullOrWhiteSpace(query.Search)
            ? null
            : query.Search.Trim();

        if (search?.Length > AdminOrderFilter.MaxSearchLength)
        {
            return Invalid(
                "Orders.InvalidSearch",
                $"Search must be at most {AdminOrderFilter.MaxSearchLength} characters.");
        }

        // Digits only: no sign, spaces or separators.
        int? orderId = int.TryParse(
            search,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var id)
                ? id
                : null;

        return Result<AdminOrderFilter>.Success(
            new AdminOrderFilter(status, paymentStatus, search, orderId));
    }

    public async Task<Result<GetAdminOrderDto>> GetByIdForAdminAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var order = await orderRepository.GetByIdAsync(
            id,
            cancellationToken);

        if (order is null)
        {
            return Result<GetAdminOrderDto>.Failure(new Error(
                "Order.NotFound",
                ErrorType.NotFound,
                "Order with this id was not found."));
        }

        var dto = mapper.Map<GetAdminOrderDto>(order);

        var customer = (await userDataReader.GetByUserIdsAsync(
            [order.UserId],
            cancellationToken))[order.UserId];

        dto.CustomerEmail = customer.Email;
        dto.CustomerFirstName = customer.FirstName;
        dto.CustomerLastName = customer.LastName;

        return Result<GetAdminOrderDto>.Success(dto);
    }
}
