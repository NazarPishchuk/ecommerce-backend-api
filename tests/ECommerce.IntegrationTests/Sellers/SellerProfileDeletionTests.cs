using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using ECommerce.Api.Controllers;
using ECommerce.Application.Authorization;
using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Sellers;
using ECommerce.Application.DTOs.Users;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Constants;
using ECommerce.Domain.Entities;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Repositories;
using ECommerce.Infrastructure.Persistence.Seeding;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Sellers;

/// <summary>
/// Administrative store deletion, bans and unbans with the Identity
/// services of the real Api.
/// </summary>
public sealed class SellerProfileDeletionTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static WebApplicationFactory<ProductsController>? _api;

    private WebApplicationFactory<ProductsController> Api =>
        _api ??= new ApiFactory(Host.ConnectionString).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddScoped(provider => ProfileReadHook.Wrap(
                    new SellerProfileRepository(
                        provider.GetRequiredService<ECommerceDbContext>())))));

    private sealed record Seller(ShopFixture Shop, int ProfileId)
    {
        public string UserId => Shop.SellerId;
    }

    private sealed record State(
        bool HasProfile,
        bool IsBanned,
        int TokenVersion,
        string Roles,
        bool ProductIsActive,
        bool ProductIsAttached);

    private async Task<T> RunAsync<TService, T>(Func<TService, Task<T>> action)
        where TService : notnull
    {
        await using var scope = Api.Services.CreateAsyncScope();

        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private async Task<Result> RunAsync(Func<ISellerProfileService, Task<Result>> action) =>
        await RunAsync<ISellerProfileService, Result>(action);

    private Task<Result> BanAsync(Seller seller) =>
        RunAsync(service => service.BanSellerAsync(seller.ProfileId, CancellationToken.None));

    private Task<Result> UnbanAsync(Seller seller) =>
        RunAsync(service => service.UnbanSellerAsync(seller.ProfileId, CancellationToken.None));

    private Task<Result> DeleteAsync(Seller seller) =>
        RunAsync(service => service.DeleteSellerProfileByIdAsync(seller.ProfileId, CancellationToken.None));

    private Task<Result<CreateSellerProfileResponse>> CreateStoreAsync(Seller seller) =>
        RunAsync<ISellerProfileService, Result<CreateSellerProfileResponse>>(service =>
            service.CreateSellerProfileAsync(
                seller.UserId,
                new CreateSellerProfileDto { StoreName = "Second store", Description = "New" },
                CancellationToken.None));

    private async Task<Seller> SeedSellerAsync(params string[] roles)
    {
        var shop = await Host.SeedShopAsync();

        await Host.QueryAsync(async db =>
        {
            await IdentityDataSeeder.SeedAsync(db, CancellationToken.None);
            return true;
        });

        foreach (var role in roles)
        {
            AssertSuccess(await RunAsync<IIdentityService, Result>(
                service => service.AddToRoleAsync(shop.SellerId, role)));
        }

        var profileId = await Host.QueryAsync(db => db.SellerProfiles
            .Where(profile => profile.UserId == shop.SellerId)
            .Select(profile => profile.Id)
            .SingleAsync());

        return new Seller(shop, profileId);
    }

    private Task<State> GetStateAsync(Seller seller) =>
        Host.QueryAsync(async db =>
        {
            var user = await db.Users.AsNoTracking().SingleAsync(user => user.Id == seller.UserId);
            var product = await db.Products.AsNoTracking()
                .SingleAsync(product => product.Id == seller.Shop.ProductId);
            var roles = await db.UserRoles
                .Where(userRole => userRole.UserId == seller.UserId)
                .Join(db.Roles, userRole => userRole.RoleId, role => role.Id, (_, role) => role.Name!)
                .OrderBy(name => name)
                .ToListAsync();

            return new State(
                await db.SellerProfiles.AnyAsync(profile => profile.UserId == seller.UserId),
                user.IsSellerBanned,
                user.TokenVersion,
                string.Join("+", roles),
                product.IsActive,
                product.SellerProfileId is not null);
        });

    private static void AssertSuccess(Result result) =>
        Assert.True(result.IsSuccess, $"{result.Error?.Code}: {result.Error?.Message}");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_RemovesTheStore_AndKeepsCustomerAccessAndTheBan(bool banned)
    {
        var seller = await SeedSellerAsync(AppRoles.Customer, AppRoles.Seller);

        if (banned)
            AssertSuccess(await BanAsync(seller));

        var before = await GetStateAsync(seller);

        AssertSuccess(await DeleteAsync(seller));

        Assert.Equal(
            new State(
                HasProfile: false,
                IsBanned: banned,
                before.TokenVersion + 1,
                AppRoles.Customer,
                ProductIsActive: false,
                ProductIsAttached: false),
            await GetStateAsync(seller));

        if (banned)
            Assert.Equal("SellerProfile.UserBanned", (await CreateStoreAsync(seller)).Error?.Code);
    }

    [Fact]
    public async Task Delete_OfABannedSellerWithAPendingOrder_IsRefusedAndRolledBack()
    {
        var seller = await SeedSellerAsync(AppRoles.Customer, AppRoles.Seller);
        var ordered = await Host.RunAsync<IOrderService, bool>(async service =>
            (await service.CheckoutAsync(seller.Shop.CustomerId, CancellationToken.None)).IsSuccess);
        Assert.True(ordered);
        AssertSuccess(await BanAsync(seller));
        var before = await GetStateAsync(seller);

        var result = await DeleteAsync(seller);

        Assert.Equal("SellerProfile.HasPendingOrders", result.Error?.Code);
        Assert.Equal(ErrorType.Conflict, result.Error!.Type);
        Assert.Equal(before, await GetStateAsync(seller));
        Assert.True(before is { HasProfile: true, ProductIsActive: true, ProductIsAttached: true });
    }

    [Fact]
    public async Task Delete_StillReportsAMissingRoleOfASellerWhoIsNotBanned()
    {
        var seller = await SeedSellerAsync(AppRoles.Customer);
        var before = await GetStateAsync(seller);

        var result = await DeleteAsync(seller);

        Assert.Equal(IdentityErrorCodes.RoleRemovalFailed, result.Error?.Code);
        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Equal(before, await GetStateAsync(seller));
    }

    [Fact]
    public async Task UnbanByUserId_AfterDeletion_AllowsANewStore()
    {
        var seller = await SeedSellerAsync(AppRoles.Customer, AppRoles.Seller);
        AssertSuccess(await BanAsync(seller));
        AssertSuccess(await DeleteAsync(seller));

        var response = await Api
            .CreateClientFor(seller.Shop.CustomerId, AppRoles.Admin)
            .PatchAsync($"/api/admin/users/{seller.UserId}/unban-seller", content: null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var unbanned = await GetStateAsync(seller);
        Assert.False(unbanned.IsBanned);
        Assert.Equal(AppRoles.Customer, unbanned.Roles);

        var created = await CreateStoreAsync(seller);
        Assert.True(created.IsSuccess, created.Error?.Message);
        Assert.Equal("Customer+Seller", (await GetStateAsync(seller)).Roles);
    }

    [Fact]
    public async Task AdminUserList_FindsABannedUserWithoutAStore()
    {
        var seller = await SeedSellerAsync(AppRoles.Customer, AppRoles.Seller);
        AssertSuccess(await BanAsync(seller));
        AssertSuccess(await DeleteAsync(seller));
        var email = await Host.QueryAsync(db => db.Users
            .Where(user => user.Id == seller.UserId)
            .Select(user => user.Email)
            .SingleAsync());

        using var admin = Api.CreateClientFor(seller.Shop.CustomerId, AppRoles.Admin);

        async Task<PagedResult<GetAdminUserDto>> ListAsync(bool sellerBanned) =>
            (await admin.GetFromJsonAsync<PagedResult<GetAdminUserDto>>(
                $"/api/admin/users?search={email}&sellerBanned={sellerBanned}"))!;

        var user = Assert.Single((await ListAsync(sellerBanned: true)).Items);
        Assert.Equal(seller.UserId, user.Id);
        Assert.Equal(email, user.Email);
        Assert.Equal([AppRoles.Customer], user.Roles);
        Assert.True(user.IsSellerBanned);
        Assert.Null(user.SellerProfileId);

        Assert.Empty((await ListAsync(sellerBanned: false)).Items);
    }

    [Fact]
    public async Task Unban_OfAUserWhoIsNotBanned_Returns204AndChangesNothing()
    {
        var seller = await SeedSellerAsync(AppRoles.Customer, AppRoles.Seller);
        AssertSuccess(await BanAsync(seller));
        AssertSuccess(await UnbanAsync(seller));

        // Identity renews the stamp on every update of the user.
        Task<string?> GetStampAsync() => Host.QueryAsync(db => db.Users
            .Where(user => user.Id == seller.UserId)
            .Select(user => user.ConcurrencyStamp)
            .SingleAsync());
        var before = await GetStateAsync(seller);
        var stamp = await GetStampAsync();
        var admin = Api.CreateClientFor(seller.Shop.CustomerId, AppRoles.Admin);

        foreach (var route in new[]
                 {
                     $"/api/admin/users/{seller.UserId}/unban-seller",
                     $"/api/admin/sellerprofiles/{seller.ProfileId}/unban"
                 })
        {
            var response = await admin.PatchAsync(route, content: null);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        Assert.Equal(before, await GetStateAsync(seller));
        Assert.Equal(stamp, await GetStampAsync());
    }

    /// <summary>
    /// The losing operation has already read the user when the other one
    /// commits: its DbContext tracks the user with the old stamp.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnbanOrDelete_WithAUserChangedMeanwhile_IsAConflictAndRolledBack(bool unbanLoses)
    {
        var seller = await SeedSellerAsync(AppRoles.Customer, AppRoles.Seller);
        AssertSuccess(await BanAsync(seller));

        await using var scope = Api.Services.CreateAsyncScope();
        var tracked = await scope.ServiceProvider
            .GetRequiredService<ECommerceDbContext>()
            .Users
            .SingleAsync(user => user.Id == seller.UserId);
        Assert.True(tracked.IsSellerBanned);

        AssertSuccess(await (unbanLoses ? DeleteAsync(seller) : UnbanAsync(seller)));
        var committed = await GetStateAsync(seller);

        var service = scope.ServiceProvider.GetRequiredService<ISellerProfileService>();
        var result = unbanLoses
            ? await service.UnbanSellerByUserIdAsync(seller.UserId, CancellationToken.None)
            : await service.DeleteSellerProfileByIdAsync(seller.ProfileId, CancellationToken.None);

        Assert.Equal(IdentityErrorCodes.ConcurrencyConflict, result.Error?.Code);
        Assert.Equal(ErrorType.Conflict, result.Error!.Type);
        Assert.Equal(committed, await GetStateAsync(seller));
    }

    /// <summary>
    /// The other operation runs completely after the first one read the
    /// profile, before its transaction starts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnbanAndDelete_Interleaved_NeverLeaveTheSellerRoleWithoutAStore(bool unbanFirst)
    {
        var seller = await SeedSellerAsync(AppRoles.Customer, AppRoles.Seller);
        AssertSuccess(await BanAsync(seller));

        Result? inner = null;
        ProfileReadHook.AfterNextRead(async () =>
            inner = await (unbanFirst ? DeleteAsync(seller) : UnbanAsync(seller)));

        var outer = await (unbanFirst ? UnbanAsync(seller) : DeleteAsync(seller))
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.NotNull(inner);
        AssertSuccess(inner.Value);
        AssertSuccess(outer);

        var state = await GetStateAsync(seller);
        Assert.False(state.HasProfile);
        Assert.False(state.IsBanned);
        Assert.Equal(AppRoles.Customer, state.Roles);
    }
}

/// <summary>
/// The real repository; runs one action after the next
/// <see cref="ISellerProfileRepository.GetByIdAsync"/> has read its result.
/// </summary>
public class ProfileReadHook : DispatchProxy
{
    private static Func<Task>? _afterNextRead;
    private ISellerProfileRepository _inner = null!;

    public static ISellerProfileRepository Wrap(ISellerProfileRepository inner)
    {
        var proxy = Create<ISellerProfileRepository, ProfileReadHook>();
        ((ProfileReadHook)(object)proxy)._inner = inner;
        return proxy;
    }

    public static void AfterNextRead(Func<Task> action) => _afterNextRead = action;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var result = method!.Invoke(_inner, args);

        return method.Name == nameof(ISellerProfileRepository.GetByIdAsync) &&
               Interlocked.Exchange(ref _afterNextRead, null) is { } action
            ? RunAfterAsync((Task<SellerProfile?>)result!, action)
            : result;
    }

    private static async Task<T> RunAfterAsync<T>(Task<T> read, Func<Task> action)
    {
        var value = await read;
        await action();
        return value;
    }
}
