using ECommerce.Application.Interfaces;
using ECommerce.Application.Mapping;
using ECommerce.Application.Orders;
using ECommerce.Application.Results;
using ECommerce.Application.Services;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Entities;
using ECommerce.Infrastructure.Identity;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
        OrderReservationOptions reservation)
    {
        _services = services;
        PaymentGateway = gateway;
        Clock = time;
        Reservation = reservation;
    }

    /// <summary>
    /// The gateway fake registered in the container (unless
    /// <c>configure</c> replaced <see cref="IPaymentGateway"/>).
    /// </summary>
    public FakePaymentGateway PaymentGateway { get; }

    public FakeTimeProvider Clock { get; }

    public OrderReservationOptions Reservation { get; }

    public static async Task<ApiTestHost> CreateAsync(
        string connectionString,
        Action<IServiceCollection>? configure = null)
    {
        var gateway = new FakePaymentGateway();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var reservation = new OrderReservationOptions();

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddDbContext<ECommerceDbContext>(options =>
            options.UseSqlServer(connectionString));
        services.AddScoped<IUnitOfWork>(sp =>
            sp.GetRequiredService<ECommerceDbContext>());
        services.AddScoped<ICartRepository, CartRepository>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<ISellerProfileRepository, SellerProfileRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<IOrderService, OrderService>();
        services.AddScoped<IOrderPaymentService, OrderPaymentService>();
        services.AddScoped<PaymentEventHandler>();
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

        return new ApiTestHost(provider, gateway, time, reservation);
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

public sealed record ShopFixture(
    string CustomerId,
    string SellerId,
    int ProductId,
    decimal OrderTotal);
