using ECommerce.Application.Interfaces;
using ECommerce.Application.Mapping;
using ECommerce.Application.Orders;
using ECommerce.Application.Results;
using ECommerce.Application.Services;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;
using ECommerce.Infrastructure.Identity;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Messaging.Refunds;
using ECommerce.Infrastructure.Orders;
using System.Text.Json;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Outbox;
using ECommerce.Infrastructure.Persistence.Repositories;
using ECommerce.IntegrationTests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// The order and payment services of ECommerce.Api wired as in Program.cs,
/// against a migrated SQL Server database. Every operation runs in its own
/// DI scope (own DbContext), as a separate HTTP request or message would.
/// </summary>
public sealed class ApiTestHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private ApiTestHost(
        ServiceProvider services,
        FakePaymentGateway gateway,
        FakeTimeProvider time,
        OrderReservationOptions reservation,
        StockFaults stockFaults,
        SqlCommandGate gate)
    {
        _services = services;
        Gate = gate;
        PaymentGateway = gateway;
        Clock = time;
        Reservation = reservation;
        StockFaults = stockFaults;
    }

    /// <summary>
    /// The gateway fake registered in the container (unless
    /// <c>configure</c> replaced <see cref="IPaymentGateway"/>).
    /// </summary>
    public FakePaymentGateway PaymentGateway { get; }

    public FakeTimeProvider Clock { get; }

    public OrderReservationOptions Reservation { get; }

    /// <summary>
    /// Faults applied to every stock return (see <see cref="FaultyProductRepository"/>).
    /// </summary>
    public StockFaults StockFaults { get; }

    /// <summary>
    /// Observes, holds or fails tagged SQL commands of every operation
    /// (attached to each scope's <see cref="ECommerceDbContext"/>).
    /// </summary>
    public SqlCommandGate Gate { get; }

    /// <summary>Scopes of this host, for consumers and workers under test.</summary>
    public IServiceScopeFactory ScopeFactory => _services.GetRequiredService<IServiceScopeFactory>();

    public string ConnectionString { get; private init; } = null!;

    public static async Task<ApiTestHost> CreateAsync(
        string connectionString,
        Action<IServiceCollection>? configure = null)
    {
        var gateway = new FakePaymentGateway();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var reservation = new OrderReservationOptions();
        var stockFaults = new StockFaults();
        var gate = new SqlCommandGate();

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddDbContext<ECommerceDbContext>(options =>
            options.UseSqlServer(connectionString).AddInterceptors(gate));
        services.AddScoped<IUnitOfWork>(sp =>
            sp.GetRequiredService<ECommerceDbContext>());
        services.AddScoped<ICartRepository, CartRepository>();
        services.AddScoped<ICartService, CartService>();
        services.AddSingleton(stockFaults);
        services.AddScoped<IProductRepository>(sp => new FaultyProductRepository(
            new ProductRepository(
                sp.GetRequiredService<ECommerceDbContext>(),
                sp.GetRequiredService<AutoMapper.IConfigurationProvider>()),
            stockFaults));
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddScoped<IProductService, ProductService>();
        services.AddScoped<ISellerProfileRepository, SellerProfileRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<IOutboxWriter, OutboxWriter>();
        services.AddScoped<IOrderService, OrderService>();
        services.AddSingleton<IDemoMode, DemoMode>();
        services.AddScoped<IAdminUserDataReader, AdminUserDataReader>();
        services.AddScoped<IDashboardRepository, DashboardRepository>();
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddScoped<IOrderPaymentService, OrderPaymentService>();
        services.AddScoped<PaymentEventHandler>();
        services.AddScoped<RefundEventHandler>();
        services.AddAutoMapper(_ => { }, typeof(OrderMappingProfile));
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton(reservation);
        services.AddSingleton<IPaymentGateway>(gateway);

        configure?.Invoke(services);

        var provider = services.BuildServiceProvider(validateScopes: true);

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider
                .GetRequiredService<ECommerceDbContext>()
                .Database.MigrateAsync();
        }

        return new ApiTestHost(provider, gateway, time, reservation, stockFaults, gate)
        {
            ConnectionString = connectionString
        };
    }

    /// <summary>
    /// A cancellation worker on this host's services and clock. Tests run
    /// one cycle at a time with <see cref="ExpiredOrderCancellationWorker.CancelExpiredOrdersAsync"/>.
    /// </summary>
    public ExpiredOrderCancellationWorker CreateExpirationWorker(int batchSize = 100)
    {
        return new ExpiredOrderCancellationWorker(
            _services.GetRequiredService<IServiceScopeFactory>(),
            Clock,
            new ExpiredOrderCancellationOptions { BatchSize = batchSize },
            NullLogger<ExpiredOrderCancellationWorker>.Instance);
    }

    public Task<Result<ExpiredOrderCancellation>> CancelExpiredAsync(
        int orderId,
        DateTimeOffset now)
    {
        return RunAsync<IOrderService, Result<ExpiredOrderCancellation>>(
            service => service.CancelExpiredAsync(
                orderId,
                now,
                CancellationToken.None));
    }

    public Task<Result> CancelAsync(int orderId, string userId)
    {
        return RunAsync<IOrderService, Result>(service =>
            service.CancelAsync(orderId, userId, CancellationToken.None));
    }

    /// <summary>
    /// Moves the clock a day forward and runs one worker cycle, so no order
    /// left by earlier tests of the class is expired afterwards. Clears
    /// <see cref="StockFaults"/>, including the stock returns of the drain.
    /// </summary>
    public async Task DrainExpiredOrdersAsync()
    {
        Clock.Advance(TimeSpan.FromDays(1));

        var cycle = await CreateExpirationWorker()
            .CancelExpiredOrdersAsync(CancellationToken.None);

        Assert.Equal(0, cycle.Failed);
        StockFaults.Reset();
    }

    public Task SetReservationExpiresAtAsync(
        int orderId,
        DateTimeOffset reservationExpiresAtUtc)
    {
        return QueryAsync(db => db.Orders
            .Where(order => order.Id == orderId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                order => order.ReservationExpiresAtUtc,
                reservationExpiresAtUtc)));
    }

    public Task<IReadOnlyList<SellerOrderStatus>> GetSellerOrderStatusesAsync(int orderId)
    {
        return QueryAsync<IReadOnlyList<SellerOrderStatus>>(async db => await db.SellerOrders
            .AsNoTracking()
            .Where(sellerOrder => sellerOrder.OrderId == orderId)
            .Select(sellerOrder => sellerOrder.Status)
            .ToListAsync());
    }

    public async Task<T> RunAsync<TService, T>(
        Func<TService, Task<T>> action)
        where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();

        return await action(
            scope.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task<T> QueryAsync<T>(
        Func<ECommerceDbContext, Task<T>> query)
    {
        await using var scope = _services.CreateAsyncScope();

        var dbContext = scope.ServiceProvider
            .GetRequiredService<ECommerceDbContext>();

        return await query(dbContext);
    }

    public Task<Order> GetOrderAsync(int orderId)
    {
        return QueryAsync(db => db.Orders
            .AsNoTracking()
            .SingleAsync(order => order.Id == orderId));
    }

    public Task<int> GetProductQuantityAsync(int productId)
    {
        return QueryAsync(db => db.Products
            .AsNoTracking()
            .Where(product => product.Id == productId)
            .Select(product => product.Quantity)
            .SingleAsync());
    }

    public Task<int> CountInboxMessagesAsync(Guid messageId)
    {
        return QueryAsync(db => db.InboxMessages
            .CountAsync(message => message.Id == messageId));
    }

    /// <summary>
    /// Creates a seller with one product and a customer whose cart holds
    /// <paramref name="cartQuantity"/> of it.
    /// </summary>
    public async Task<ShopFixture> SeedShopAsync(
        int stock = 10,
        int cartQuantity = 2,
        decimal price = 12.50m)
    {
        var suffix = Guid.NewGuid().ToString("N");

        return await QueryAsync(async db =>
        {
            var customer = NewUser($"customer-{suffix}");
            var seller = NewUser($"seller-{suffix}");
            db.Users.AddRange(customer, seller);

            var category = new Category
            {
                Name = $"Category {suffix}",
                NormalizedName = $"CATEGORY {suffix}".ToUpperInvariant()
            };

            var sellerProfile = new SellerProfile
            {
                UserId = seller.Id,
                StoreName = $"Store {suffix[..8]}",
                Description = "Test store",
                CreatedAt = DateTime.UtcNow
            };

            var product = new Product
            {
                Name = $"Product {suffix[..8]}",
                Description = "Test product",
                Price = price,
                Quantity = stock,
                Category = category,
                SellerProfile = sellerProfile,
                IsActive = true
            };

            var cart = new Cart { UserId = customer.Id };
            cart.CartItems.Add(new CartItem
            {
                Product = product,
                Quantity = cartQuantity
            });

            db.AddRange(category, sellerProfile, product, cart);
            await db.SaveChangesAsync();

            return new ShopFixture(
                customer.Id,
                seller.Id,
                product.Id,
                price * cartQuantity);
        });
    }

    /// <summary>
    /// Creates a seller with <paramref name="products"/>, saved one by one
    /// (ascending ids), in a new category or in <paramref name="categoryId"/>.
    /// </summary>
    public async Task<CatalogSeed> SeedCatalogAsync(
        IReadOnlyList<CatalogProduct> products,
        int? categoryId = null)
    {
        var suffix = Guid.NewGuid().ToString("N");

        return await QueryAsync(async db =>
        {
            var seller = NewUser($"seller-{suffix}");
            db.Users.Add(seller);

            var category = categoryId is { } id
                ? await db.Categories.SingleAsync(category => category.Id == id)
                : db.Categories.Add(new Category
                {
                    Name = $"Category {suffix}",
                    NormalizedName = $"CATEGORY {suffix}".ToUpperInvariant()
                }).Entity;

            var sellerProfile = new SellerProfile
            {
                UserId = seller.Id,
                StoreName = $"Store {suffix[..8]}",
                Description = "Test store",
                CreatedAt = DateTime.UtcNow
            };
            db.Add(sellerProfile);
            await db.SaveChangesAsync();

            var productIds = new List<int>();

            foreach (var item in products)
            {
                var product = new Product
                {
                    Name = item.Name,
                    Description = "Test product",
                    Price = item.Price,
                    Quantity = item.Quantity,
                    ImageUrl = item.ImageUrl,
                    CategoryId = category.Id,
                    SellerProfileId = sellerProfile.Id,
                    IsActive = item.IsActive,
                    IsBlocked = item.IsBlocked
                };

                db.Add(product);
                await db.SaveChangesAsync();
                productIds.Add(product.Id);
            }

            return new CatalogSeed(
                category.Id,
                category.Name,
                seller.Id,
                sellerProfile.Id,
                sellerProfile.StoreName,
                productIds);
        });
    }

    /// <summary>
    /// Creates one seller with one product (stock <paramref name="stock"/>)
    /// per entry of <paramref name="cartQuantities"/> and checks out one
    /// cart that holds all of them, so the order has one seller order per
    /// seller. Products are created in the given order (ascending ids).
    /// </summary>
    public async Task<(string CustomerId, int[] ProductIds, int OrderId)> CreateMultiSellerOrderAsync(
        int stock,
        params int[] cartQuantities)
    {
        var suffix = Guid.NewGuid().ToString("N");

        var (customerId, productIds) = await QueryAsync(async db =>
        {
            var customer = NewUser($"customer-{suffix}");
            db.Users.Add(customer);

            var category = new Category
            {
                Name = $"Category {suffix}",
                NormalizedName = $"CATEGORY {suffix}".ToUpperInvariant()
            };
            db.Add(category);

            var cart = new Cart { UserId = customer.Id };
            db.Add(cart);

            var products = new List<Product>();

            for (var i = 0; i < cartQuantities.Length; i++)
            {
                var seller = NewUser($"seller-{i}-{suffix}");
                db.Users.Add(seller);

                var product = new Product
                {
                    Name = $"Product {i} {suffix[..8]}",
                    Description = "Test product",
                    Price = 10m,
                    Quantity = stock,
                    Category = category,
                    SellerProfile = new SellerProfile
                    {
                        UserId = seller.Id,
                        StoreName = $"Store {i} {suffix[..8]}",
                        Description = "Test store",
                        CreatedAt = DateTime.UtcNow
                    },
                    IsActive = true
                };

                products.Add(product);
                db.Add(product);

                // Saved one by one, so the ids follow the given order.
                await db.SaveChangesAsync();

                cart.CartItems.Add(new CartItem
                {
                    Product = product,
                    Quantity = cartQuantities[i]
                });
            }

            await db.SaveChangesAsync();

            return (customer.Id, products.Select(product => product.Id).ToArray());
        });

        var orderId = await RunAsync<IOrderService, int>(async service =>
        {
            var checkout = await service.CheckoutAsync(
                customerId,
                CancellationToken.None);

            Assert.True(checkout.IsSuccess, checkout.Error?.Message);

            return checkout.Value!.Id;
        });

        return (customerId, productIds, orderId);
    }

    /// <summary>Seeds a shop and checks the customer's cart out.</summary>
    public async Task<(ShopFixture Shop, int OrderId)> CreateOrderAsync(
        int stock = 10,
        int cartQuantity = 2)
    {
        var shop = await SeedShopAsync(stock, cartQuantity);

        var result = await RunAsync<IOrderService, int>(async service =>
        {
            var checkout = await service.CheckoutAsync(
                shop.CustomerId,
                CancellationToken.None);

            Assert.True(checkout.IsSuccess, checkout.Error?.Message);

            return checkout.Value!.Id;
        });

        return (shop, result);
    }

    public Task<Result<CreateOrderPaymentResult>> PayAsync(
        int orderId,
        string userId)
    {
        return RunAsync<IOrderPaymentService, Result<CreateOrderPaymentResult>>(
            service => service.CreatePaymentAsync(
                orderId,
                userId,
                CancellationToken.None));
    }

    public Task<PaymentEventHandlingResult> PublishAsync(PaymentSucceeded message)
    {
        return RunAsync<PaymentEventHandler, PaymentEventHandlingResult>(
            handler => handler.HandleAsync(message, CancellationToken.None));
    }

    public Task<PaymentEventHandlingResult> PublishAsync(PaymentFailed message)
    {
        return RunAsync<PaymentEventHandler, PaymentEventHandlingResult>(
            handler => handler.HandleAsync(message, CancellationToken.None));
    }

    public static PaymentSucceeded Succeeded(
        int orderId,
        Guid paymentId,
        decimal amount,
        DateTime? paidAtUtc = null,
        string currency = "EUR")
    {
        return new PaymentSucceeded(
            Guid.NewGuid(),
            paymentId,
            orderId,
            amount,
            currency,
            paidAtUtc ?? new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            DateTime.UtcNow);
    }

    public static PaymentFailed Failed(
        int orderId,
        Guid paymentId,
        decimal amount)
    {
        return new PaymentFailed(
            Guid.NewGuid(),
            paymentId,
            orderId,
            amount,
            "EUR",
            DateTime.UtcNow);
    }

    /// <summary>
    /// Creates one seller per entry of <paramref name="cartQuantities"/>
    /// (product price 10), checks out and pays the order: it is Paid, with
    /// one pending seller order per seller.
    /// </summary>
    public async Task<PaidOrder> CreatePaidOrderAsync(int stock, params int[] cartQuantities)
    {
        var (customerId, productIds, orderId) = await CreateMultiSellerOrderAsync(stock, cartQuantities);

        var paymentId = (await PayAsync(orderId, customerId)).Value!.PaymentId;
        var total = cartQuantities.Sum(quantity => quantity * 10m);
        var paid = await PublishAsync(Succeeded(orderId, paymentId, total));
        Assert.Equal(PaymentEventHandlingResult.Processed, paid);

        var sellerOrders = await QueryAsync(async db =>
        {
            var rows = await db.SellerOrders
                .AsNoTracking()
                .Where(sellerOrder => sellerOrder.OrderId == orderId)
                .Select(sellerOrder => new
                {
                    sellerOrder.Id,
                    SellerId = sellerOrder.SellerProfile!.UserId,
                    ProductId = sellerOrder.OrderItems.Select(item => item.ProductId).Single(),
                    Amount = sellerOrder.OrderItems.Sum(item => item.UnitPrice * item.Quantity)
                })
                .ToListAsync();

            return rows
                .OrderBy(row => Array.IndexOf(productIds, row.ProductId))
                .Select(row => new PaidSellerOrder(row.Id, row.SellerId, row.ProductId, row.Amount))
                .ToList();
        });

        return new PaidOrder(customerId, orderId, paymentId, total, sellerOrders);
    }

    public Task<Result> RejectAsync(int sellerOrderId, string sellerId)
    {
        return RunAsync<IOrderService, Result>(service =>
            service.RejectSellerOrderAsync(sellerOrderId, sellerId, CancellationToken.None));
    }

    public Task<Result> ConfirmAsync(int sellerOrderId, string sellerId)
    {
        return RunAsync<IOrderService, Result>(service =>
            service.ConfirmSellerOrderAsync(sellerOrderId, sellerId, CancellationToken.None));
    }

    public Task<SellerOrder> GetSellerOrderAsync(int sellerOrderId)
    {
        return QueryAsync(db => db.SellerOrders
            .AsNoTracking()
            .SingleAsync(sellerOrder => sellerOrder.Id == sellerOrderId));
    }

    /// <summary>The <c>refund.requested</c> outbox rows of an order, oldest first.</summary>
    public async Task<IReadOnlyList<(OutboxMessage Message, RefundRequested Command)>> GetRefundRequestsAsync(int orderId)
    {
        var messages = await QueryAsync(db => db.OutboxMessages
            .AsNoTracking()
            .Where(message => message.RoutingKey == MessageRoutingKeys.RefundRequested)
            .OrderBy(message => message.OccurredAtUtc)
            .ToListAsync());

        return messages
            .Select(message => (message, JsonSerializer.Deserialize<RefundRequested>(message.Payload)!))
            .Where(pair => pair.Item2.OrderId == orderId)
            .ToList();
    }

    public Task<PaymentEventHandlingResult> PublishAsync(RefundSucceeded message)
    {
        return RunAsync<RefundEventHandler, PaymentEventHandlingResult>(
            handler => handler.HandleAsync(message, CancellationToken.None));
    }

    public Task<PaymentEventHandlingResult> PublishAsync(RefundFailed message)
    {
        return RunAsync<RefundEventHandler, PaymentEventHandlingResult>(
            handler => handler.HandleAsync(message, CancellationToken.None));
    }

    /// <summary>The <c>refund.requested</c> command written for a rejected seller order.</summary>
    public async Task<RefundRequested> GetRefundRequestAsync(PaidOrder order, PaidSellerOrder sellerOrder)
    {
        var refundId = (await GetSellerOrderAsync(sellerOrder.Id)).RefundId;

        return (await GetRefundRequestsAsync(order.OrderId))
            .Single(request => request.Command.RefundId == refundId)
            .Command;
    }

    public static RefundSucceeded RefundSucceededFor(RefundRequested command, DateTime? completedAtUtc = null) =>
        new(
            Guid.NewGuid(),
            command.RefundId,
            command.PaymentId,
            command.OrderId,
            command.Amount,
            command.Currency,
            completedAtUtc ?? new DateTime(2026, 12, 2, 9, 30, 0, DateTimeKind.Utc),
            DateTime.UtcNow);

    public static RefundFailed RefundFailedFor(RefundRequested command, string failureCode = "Refund.Declined") =>
        new(
            Guid.NewGuid(),
            command.RefundId,
            command.PaymentId,
            command.OrderId,
            command.Amount,
            command.Currency,
            failureCode,
            new DateTime(2026, 12, 2, 9, 30, 0, DateTimeKind.Utc),
            DateTime.UtcNow);

    public Task SetSellerBannedAsync(string sellerId, bool banned)
    {
        return QueryAsync(db => db.Users
            .Where(user => user.Id == sellerId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.IsSellerBanned, banned)));
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    private static ApplicationUser NewUser(string name)
    {
        return new ApplicationUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = name,
            NormalizedUserName = name.ToUpperInvariant(),
            Email = $"{name}@example.test",
            NormalizedEmail = $"{name}@example.test".ToUpperInvariant(),
            EmailConfirmed = true,
            FirstName = "Test",
            LastName = "User",
            SecurityStamp = Guid.NewGuid().ToString()
        };
    }
}

public sealed record PaidSellerOrder(int Id, string SellerId, int ProductId, decimal Amount);

public sealed record PaidOrder(
    string CustomerId,
    int OrderId,
    Guid PaymentId,
    decimal Total,
    IReadOnlyList<PaidSellerOrder> SellerOrders);

public sealed record CatalogProduct(
    string Name,
    decimal Price,
    int Quantity = 10,
    bool IsActive = true,
    bool IsBlocked = false,
    string? ImageUrl = null);

public sealed record CatalogSeed(
    int CategoryId,
    string CategoryName,
    string SellerId,
    int SellerProfileId,
    string StoreName,
    IReadOnlyList<int> ProductIds);

public sealed record ShopFixture(
    string CustomerId,
    string SellerId,
    int ProductId,
    decimal OrderTotal);
