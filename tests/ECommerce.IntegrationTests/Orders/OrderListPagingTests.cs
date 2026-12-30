using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Orders.Admin;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Orders;

/// <summary>
/// The customer, seller and admin order lists are paged in SQL, newest
/// first with the id as tie-breaker. Orders are inserted directly, so tests
/// control their creation time.
/// </summary>
public sealed class OrderListPagingTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    /// <summary>
    /// A page of the list as order ids (the seller list by its parent order).
    /// </summary>
    private Task<Result<PagedResult<int>>> ListAsync(
        string list,
        ShopFixture shop,
        int? page = null,
        int? pageSize = null)
    {
        var query = new GetAdminOrdersQuery { Page = page, PageSize = pageSize };
        var cancellationToken = CancellationToken.None;

        return Host.RunAsync<IOrderService, Result<PagedResult<int>>>(async service => list switch
        {
            "customer" => OrderIds(
                await service.GetMineAsync(shop.CustomerId, query, cancellationToken),
                order => order.Id),
            "seller" => OrderIds(
                await service.GetMineSellerOrdersAsync(shop.SellerId, query, cancellationToken),
                sellerOrder => sellerOrder.OrderId),
            "admin" => OrderIds(
                await service.GetAllForAdminAsync(query, cancellationToken),
                order => order.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(list), list, null)
        });
    }

    private static Result<PagedResult<int>> OrderIds<T>(
        Result<PagedResult<T>> result,
        Func<T, int> orderId)
    {
        if (result.IsFailure)
            return Result<PagedResult<int>>.Failure(result.Error!);

        var page = result.Value!;

        return Result<PagedResult<int>>.Success(new PagedResult<int>(
            page.Items.Select(orderId).ToList(),
            page.Page,
            page.PageSize,
            page.TotalCount));
    }

    private async Task<PagedResult<int>> PageAsync(
        string list,
        ShopFixture shop,
        int? page = null,
        int? pageSize = null)
    {
        var result = await ListAsync(list, shop, page, pageSize);

        Assert.True(result.IsSuccess, result.Error?.Message);

        return result.Value!;
    }

    /// <summary>A day after the newest order of the database, so new orders lead the admin list.</summary>
    private async Task<DateTimeOffset> NextCreatedAtAsync()
    {
        var newest = await Host.QueryAsync(db => db.Orders.MaxAsync(order => (DateTimeOffset?)order.CreatedAt));

        return (newest ?? DateTimeOffset.UtcNow).AddDays(1);
    }

    /// <summary>
    /// Inserts one order per <paramref name="createdAt"/> for the shop's
    /// customer, each with one seller order of the shop's seller; saved one
    /// by one, so the ids ascend in the given order.
    /// </summary>
    private Task<int[]> InsertOrdersAsync(
        ShopFixture shop,
        bool paid,
        params DateTimeOffset[] createdAt)
    {
        return Host.QueryAsync(async db =>
        {
            var sellerProfile = await db.SellerProfiles
                .AsNoTracking()
                .SingleAsync(profile => profile.UserId == shop.SellerId);

            var ids = new List<int>();

            foreach (var created in createdAt)
            {
                var paymentId = paid ? Guid.NewGuid() : (Guid?)null;

                var order = new Order
                {
                    UserId = shop.CustomerId,
                    Status = OrderStatus.Pending,
                    PaymentStatus = paid ? OrderPaymentStatus.Paid : OrderPaymentStatus.Unpaid,
                    PaymentAttemptId = paymentId,
                    PaymentId = paymentId,
                    PaidAtUtc = paid ? created : null,
                    TotalAmount = 10m,
                    CreatedAt = created,
                    ReservationExpiresAtUtc = created.AddMinutes(30)
                };

                var sellerOrder = new SellerOrder
                {
                    SellerProfileId = sellerProfile.Id,
                    StoreName = sellerProfile.StoreName,
                    Status = SellerOrderStatus.Pending,
                    RefundStatus = SellerOrderRefundStatus.None
                };

                sellerOrder.OrderItems.Add(new OrderItem
                {
                    ProductId = shop.ProductId,
                    ProductName = "Test product",
                    UnitPrice = 10m,
                    Quantity = 1
                });

                order.SellerOrders.Add(sellerOrder);
                db.Orders.Add(order);
                await db.SaveChangesAsync();

                ids.Add(order.Id);
            }

            return ids.ToArray();
        });
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("seller")]
    [InlineData("admin")]
    public async Task List_ShowsOnlyOwnOrders_NewestFirstThenByIdDescending_AndPaged(string list)
    {
        // "other" has its own customer and seller: its orders are foreign to
        // the customer and seller lists of "shop", but the admin sees them.
        var shop = await Host.SeedShopAsync();
        var other = await Host.SeedShopAsync();
        var newest = await NextCreatedAtAsync();
        var older = newest.AddHours(-1);

        // Inserted out of chronological order (ids ascend in this order), so
        // sorting by id alone would put c before b; equal times leave the
        // order to the id.
        var a = (await InsertOrdersAsync(shop, paid: true, older))[0];
        var foreignNewest = (await InsertOrdersAsync(other, paid: true, newest))[0];
        var bc = await InsertOrdersAsync(shop, paid: true, newest, older);
        var (b, c) = (bc[0], bc[1]);
        var foreignOlder = (await InsertOrdersAsync(other, paid: true, older))[0];
        var d = (await InsertOrdersAsync(shop, paid: true, newest))[0];

        int[] expected = list == "admin"
            ? [d, b, foreignNewest, foreignOlder, c, a]
            : [d, b, c, a];

        // The admin list also counts the orders of earlier tests; they are
        // all older, so the first three pages hold exactly these six.
        var expectedTotal = list == "admin"
            ? await Host.QueryAsync(db => db.Orders.CountAsync())
            : expected.Length;

        var pages = new[]
        {
            await PageAsync(list, shop, page: 1, pageSize: 2),
            await PageAsync(list, shop, page: 2, pageSize: 2),
            await PageAsync(list, shop, page: 3, pageSize: 2)
        };

        var items = pages.SelectMany(page => page.Items).ToList();

        Assert.Equal(expected, items);
        Assert.All(pages, page =>
        {
            Assert.Equal(expectedTotal, page.TotalCount);
            Assert.Equal((expectedTotal + 1) / 2, page.TotalPages);
        });

        if (list != "admin")
        {
            Assert.DoesNotContain(foreignNewest, items);
            Assert.DoesNotContain(foreignOlder, items);
        }

        var pastTheEnd = await PageAsync(list, shop, page: 1_000_000, pageSize: 2);
        Assert.Empty(pastTheEnd.Items);
        Assert.Equal(expectedTotal, pastTheEnd.TotalCount);
    }

    [Fact]
    public async Task SellerList_NeitherListsNorCountsUnpaidOrders()
    {
        var shop = await Host.SeedShopAsync();
        var createdAt = await NextCreatedAtAsync();

        var paid = await InsertOrdersAsync(shop, paid: true, createdAt);
        var unpaid = await InsertOrdersAsync(shop, paid: false, createdAt.AddMinutes(1));

        var seller = await PageAsync("seller", shop);
        Assert.Equal(paid, seller.Items);
        Assert.Equal(1, seller.TotalCount);

        var customer = await PageAsync("customer", shop);
        Assert.Equal([unpaid[0], paid[0]], customer.Items);
        Assert.Equal(2, customer.TotalCount);
    }

    [Theory]
    [InlineData("customer", 0, null, "Pagination.InvalidPage")]
    [InlineData("customer", null, 0, "Pagination.InvalidPageSize")]
    [InlineData("seller", -1, null, "Pagination.InvalidPage")]
    [InlineData("seller", null, 101, "Pagination.InvalidPageSize")]
    [InlineData("admin", int.MaxValue, 100, "Pagination.OffsetTooLarge")]
    [InlineData("admin", null, 101, "Pagination.InvalidPageSize")]
    public async Task InvalidPaging_IsAValidationError(
        string list,
        int? page,
        int? pageSize,
        string code)
    {
        var shop = await Host.SeedShopAsync();

        var result = await ListAsync(list, shop, page, pageSize);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Equal(code, result.Error.Code);
    }

    /// <summary>
    /// Gives the shop's customer an own name and an email address without
    /// digits, so that an order id never matches it.
    /// </summary>
    private Task SetCustomerAsync(ShopFixture shop, string email, string firstName, string lastName) =>
        Host.QueryAsync(db => db.Users
            .Where(user => user.Id == shop.CustomerId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.Email, email)
                .SetProperty(user => user.FirstName, firstName)
                .SetProperty(user => user.LastName, lastName)));

    [Fact]
    public async Task AdminOrders_ShowTheCustomer_AndAreFoundByIdAndByEmail()
    {
        var shop = await Host.SeedShopAsync();
        var other = await Host.SeedShopAsync();
        await SetCustomerAsync(shop, "ada.lovelace@example.test", "Ada", "Lovelace");
        await SetCustomerAsync(other, "alan.turing@example.test", "Alan", "Turing");
        var createdAt = await NextCreatedAtAsync();
        var orderId = (await InsertOrdersAsync(shop, paid: true, createdAt))[0];
        var otherId = (await InsertOrdersAsync(other, paid: true, createdAt))[0];

        async Task<IReadOnlyList<GetAdminOrderListDto>> SearchAsync(string? search)
        {
            var result = await Host.RunAsync<IOrderService, Result<PagedResult<GetAdminOrderListDto>>>(
                service => service.GetAllForAdminAsync(
                    new GetAdminOrdersQuery { Search = search },
                    CancellationToken.None));

            Assert.True(result.IsSuccess, result.Error?.Message);
            return result.Value!.Items;
        }

        // The two newest orders of the database.
        var all = await SearchAsync(null);
        Assert.Equal(
            [(otherId, "alan.turing@example.test", "Alan", "Turing"),
             (orderId, "ada.lovelace@example.test", "Ada", "Lovelace")],
            all.Take(2).Select(order => (
                order.Id,
                order.CustomerEmail,
                order.CustomerFirstName,
                order.CustomerLastName)));

        Assert.Equal(orderId, Assert.Single(await SearchAsync("LOVELACE@ex")).Id);

        // Emails of earlier tests may contain the digits of the id as well.
        var byId = (await SearchAsync(orderId.ToString())).Select(order => order.Id).ToList();
        Assert.Contains(orderId, byId);
        Assert.DoesNotContain(otherId, byId);

        var details = await Host.RunAsync<IOrderService, Result<GetAdminOrderDto>>(service =>
            service.GetByIdForAdminAsync(orderId, CancellationToken.None));
        Assert.Equal("ada.lovelace@example.test", details.Value!.CustomerEmail);
        Assert.Equal("Ada", details.Value.CustomerFirstName);
        Assert.Equal("Lovelace", details.Value.CustomerLastName);
    }
}
