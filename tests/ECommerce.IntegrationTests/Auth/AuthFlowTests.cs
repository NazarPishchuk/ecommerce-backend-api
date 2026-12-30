using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ECommerce.Api.Controllers;
using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.DTOs.Carts;
using ECommerce.Application.DTOs.Sellers;
using ECommerce.Contracts.Messaging;
using ECommerce.Domain.Constants;
using ECommerce.Infrastructure.Persistence.Seeding;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.IntegrationTests.Auth;

/// <summary>
/// Registration, login, lockout and token revocation over HTTP, with the
/// real Identity services and JWT validation. Every test registers its own
/// user.
/// </summary>
public sealed class AuthFlowTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const string Password = "Auth-Test-Passw0rd!";
    private const string WrongPassword = "Wrong-Test-Passw0rd!";

    private const string Cart = "/api/carts";
    private const string Stores = "/api/sellerprofiles";
    private const string MyStore = "/api/sellerprofiles/mine";

    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static WebApplicationFactory<ProductsController>? _api;

    // All tests share one client address, so the default limits of the auth
    // endpoints would be used up within the class.
    private WebApplicationFactory<ProductsController> Api =>
        _api ??= new ApiFactory(Host.ConnectionString).WithWebHostBuilder(builder => builder
            .UseSetting("RateLimiting:LoginPerMinute", "1000")
            .UseSetting("RateLimiting:RegisterPerMinute", "1000"));

    private sealed record Account(string UserId, string Email);

    [Fact]
    public async Task Registration_CreatesACustomerWithACart_WhoCanLogInOnlyAfterConfirmingTheEmail()
    {
        var account = await RegisterAsync();

        Assert.Equal([AppRoles.Customer], await GetRolesAsync(account));
        Assert.Equal(1, await Host.QueryAsync(db => db.Carts
            .CountAsync(cart => cart.UserId == account.UserId)));

        await AssertProblemAsync(
            await LoginAsync(account.Email, Password),
            HttpStatusCode.Forbidden,
            AuthErrorCodes.SignInNotAllowed);

        await ConfirmEmailAsync(account);

        var client = CreateClient(await GetTokenAsync(account));
        var cart = await client.GetFromJsonAsync<GetCartDto>(Cart);
        Assert.Empty(cart!.Items);
    }

    [Fact]
    public async Task WrongPasswordAndUnknownEmail_GetTheSameResponse()
    {
        var account = await RegisterConfirmedAsync();

        var wrongPassword = await AssertProblemAsync(
            await LoginAsync(account.Email, WrongPassword),
            HttpStatusCode.Unauthorized,
            AuthErrorCodes.InvalidCredentials);
        var unknownEmail = await AssertProblemAsync(
            await LoginAsync(NewEmail(), WrongPassword),
            HttpStatusCode.Unauthorized,
            AuthErrorCodes.InvalidCredentials);

        // The only part that differs between any two requests.
        Assert.True(wrongPassword.Remove("traceId"));
        Assert.True(unknownEmail.Remove("traceId"));
        Assert.Equal(wrongPassword.ToJsonString(), unknownEmail.ToJsonString());
    }

    [Fact]
    public async Task RepeatedFailedLogins_LockTheAccount_EvenForTheCorrectPassword()
    {
        var account = await RegisterConfirmedAsync();

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await AssertProblemAsync(
                await LoginAsync(account.Email, WrongPassword),
                HttpStatusCode.Unauthorized,
                AuthErrorCodes.InvalidCredentials);
        }

        // The fifth failure starts the lockout.
        foreach (var password in new[] { WrongPassword, Password })
        {
            await AssertProblemAsync(
                await LoginAsync(account.Email, password),
                HttpStatusCode.Forbidden,
                AuthErrorCodes.AccountLocked);
        }

        // Ends the lockout without waiting: nothing else blocked the login.
        var ended = await Host.QueryAsync(db => db.Users
            .Where(user => user.Id == account.UserId && user.LockoutEnd > DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                user => user.LockoutEnd,
                DateTimeOffset.UtcNow.AddMinutes(-1))));
        Assert.Equal(1, ended);

        await GetTokenAsync(account);
    }

    [Fact]
    public async Task OpeningAStoreAndBanningTheSeller_RevokeEarlierTokens()
    {
        var account = await RegisterConfirmedAsync();
        var customer = CreateClient(await GetTokenAsync(account));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(customer, Cart));

        var opened = await OpenStoreAsync(customer);
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        var store = (await opened.Content.ReadFromJsonAsync<CreateSellerProfileResponse>())!;

        var seller = CreateClient(store.Auth.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(customer, Cart));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(seller, MyStore));

        // Any existing user works: the Admin role comes from the token.
        var admin = Api.CreateClientFor((await Host.SeedShopAsync()).CustomerId, AppRoles.Admin);
        var ban = await admin.PatchAsync(
            $"/api/admin/sellerprofiles/{store.SellerProfile.Id}/ban",
            content: null);
        Assert.Equal(HttpStatusCode.NoContent, ban.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(seller, MyStore));

        var banned = CreateClient(await GetTokenAsync(account));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(banned, Cart));

        // Refused by the missing role, so without a business error code.
        await AssertProblemAsync(
            await banned.GetAsync(MyStore),
            HttpStatusCode.Forbidden,
            code: null);
        await AssertProblemAsync(
            await OpenStoreAsync(banned),
            HttpStatusCode.Forbidden,
            "SellerProfile.UserBanned");
    }

    private static string NewEmail() => $"auth-{Guid.NewGuid():N}@example.test";

    private async Task<Account> RegisterAsync()
    {
        // The test database is migrated without the seeding of Program.cs.
        await Host.QueryAsync(async db =>
        {
            await IdentityDataSeeder.SeedAsync(db, CancellationToken.None);
            return true;
        });

        var email = NewEmail();
        var response = await Api.CreateClient().PostAsJsonAsync(
            "/api/auth/register",
            new { firstName = "Test", lastName = "User", email, password = Password });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return new Account(
            (await response.Content.ReadFromJsonAsync<RegisterResponse>())!.Id,
            email);
    }

    private async Task<Account> RegisterConfirmedAsync()
    {
        var account = await RegisterAsync();
        await ConfirmEmailAsync(account);
        return account;
    }

    /// <summary>Confirms with the token of the user's outbox message.</summary>
    private async Task ConfirmEmailAsync(Account account)
    {
        var payloads = await Host.QueryAsync(db => db.OutboxMessages
            .Where(message => message.RoutingKey == MessageRoutingKeys.EmailConfirmationRequested)
            .Select(message => message.Payload)
            .ToListAsync());

        var request = Assert.Single(
            payloads.Select(payload => JsonSerializer.Deserialize<EmailConfirmationRequested>(payload)!),
            message => message.UserId == account.UserId);
        Assert.Equal(account.Email, request.Email);

        var response = await Api.CreateClient().GetAsync(
            $"/api/auth/confirm-email?userId={account.UserId}" +
            $"&token={Uri.EscapeDataString(request.ConfirmationToken)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task<HttpResponseMessage> LoginAsync(string email, string password) =>
        Api.CreateClient().PostAsJsonAsync("/api/auth/login", new { email, password });

    private async Task<string> GetTokenAsync(Account account)
    {
        var response = await LoginAsync(account.Email, Password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
    }

    private HttpClient CreateClient(string accessToken)
    {
        var client = Api.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        return client;
    }

    private static Task<HttpResponseMessage> OpenStoreAsync(HttpClient client) =>
        client.PostAsJsonAsync(Stores, new { storeName = "Test store", description = "Test" });

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string url) =>
        (await client.GetAsync(url)).StatusCode;

    private Task<List<string>> GetRolesAsync(Account account) =>
        Host.QueryAsync(db => db.UserRoles
            .Where(userRole => userRole.UserId == account.UserId)
            .Join(db.Roles, userRole => userRole.RoleId, role => role.Id, (_, role) => role.Name!)
            .ToListAsync());

    /// <summary>Returns the problem body for further checks.</summary>
    private static async Task<JsonObject> AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string? code)
    {
        Assert.Equal(status, response.StatusCode);

        var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(code, problem["code"]?.GetValue<string>());

        return problem;
    }
}
