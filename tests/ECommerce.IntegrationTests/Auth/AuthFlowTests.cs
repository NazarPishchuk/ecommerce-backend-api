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
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace ECommerce.IntegrationTests.Auth;

/// <summary>
/// Registration, login, sessions, lockout and token revocation over HTTP,
/// with the real Identity services and JWT validation. Every test registers
/// its own user. Sessions use the clock of the test host; access tokens are
/// issued and validated in real time.
/// </summary>
public sealed class AuthFlowTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer)
{
    private const string Password = "Auth-Test-Passw0rd!";
    private const string WrongPassword = "Wrong-Test-Passw0rd!";

    private const string RefreshCookie = "refresh_token";

    private const string Cart = "/api/carts";
    private const string Me = "/api/auth/me";
    private const string Stores = "/api/sellerprofiles";
    private const string MyStore = "/api/sellerprofiles/mine";

    // One Api per test class, on the class's database (see ApiIntegrationTest).
    private static WebApplicationFactory<ProductsController>? _api;

    // All tests share one client address, so the default limits of the auth
    // endpoints would be used up within the class.
    private WebApplicationFactory<ProductsController> Api =>
        _api ??= new ApiFactory(Host.ConnectionString).WithWebHostBuilder(builder => builder
            .UseSetting("RateLimiting:LoginPerMinute", "1000")
            .UseSetting("RateLimiting:RegisterPerMinute", "1000")
            .UseSetting("RateLimiting:GlobalPerMinute", "1000")
            .ConfigureTestServices(services =>
                services.AddSingleton<TimeProvider>(Host.Clock)));

    private sealed record Account(string UserId, string Email);

    /// <summary>What a browser holds after a login or refresh.</summary>
    private sealed record Session(string AccessToken, string RefreshToken);

    [Fact]
    public async Task Registration_CreatesACustomerWithACart_WhoCanLogInOnlyAfterConfirmingTheEmail()
    {
        var account = await RegisterAsync();

        Assert.Equal([AppRoles.Customer], await GetRolesAsync(account));
        Assert.Equal(1, await Host.QueryAsync(db => db.Carts
            .CountAsync(cart => cart.UserId == account.UserId)));

        await ApiClientExtensions.AssertProblemAsync(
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

        var wrongPassword = await ApiClientExtensions.AssertProblemAsync(
            await LoginAsync(account.Email, WrongPassword),
            HttpStatusCode.Unauthorized,
            AuthErrorCodes.InvalidCredentials);
        var unknownEmail = await ApiClientExtensions.AssertProblemAsync(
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
            await ApiClientExtensions.AssertProblemAsync(
                await LoginAsync(account.Email, WrongPassword),
                HttpStatusCode.Unauthorized,
                AuthErrorCodes.InvalidCredentials);
        }

        // The fifth failure starts the lockout.
        foreach (var password in new[] { WrongPassword, Password })
        {
            await ApiClientExtensions.AssertProblemAsync(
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
        var session = await SignInAsync(account);
        var customer = CreateClient(session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(customer, Cart));

        var opened = await OpenStoreAsync(customer);
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        var store = (await opened.Content.ReadFromJsonAsync<CreateSellerProfileResponse>())!;

        var seller = CreateClient(store.Auth.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(customer, Cart));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(seller, MyStore));

        // The session continues with the new role and token version.
        session = await ReadSessionAsync(await RefreshAsync(session.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(CreateClient(session.AccessToken), MyStore));

        // Any existing user works: the Admin role comes from the token.
        var admin = Api.CreateClientFor((await Host.SeedShopAsync()).CustomerId, AppRoles.Admin);
        var ban = await admin.PatchAsync(
            $"/api/admin/sellerprofiles/{store.SellerProfile.Id}/ban",
            content: null);
        Assert.Equal(HttpStatusCode.NoContent, ban.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(seller, MyStore));

        // It also survives the ban, but without the Seller role.
        session = await ReadSessionAsync(await RefreshAsync(session.RefreshToken));
        var refreshed = CreateClient(session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(refreshed, Cart));
        Assert.Equal(HttpStatusCode.Forbidden, await GetStatusAsync(refreshed, MyStore));

        var banned = CreateClient(await GetTokenAsync(account));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(banned, Cart));

        // Refused by the missing role, so without a business error code.
        await ApiClientExtensions.AssertProblemAsync(
            await banned.GetAsync(MyStore),
            HttpStatusCode.Forbidden,
            code: null);
        await ApiClientExtensions.AssertProblemAsync(
            await OpenStoreAsync(banned),
            HttpStatusCode.Forbidden,
            "SellerProfile.UserBanned");
    }

    [Fact]
    public async Task ConfirmingTheEmail_WorksTwice_ButNotWithAWrongToken()
    {
        var account = await RegisterAsync();

        await ApiClientExtensions.AssertProblemAsync(
            await PostConfirmationAsync(account, "wrong-token"),
            HttpStatusCode.BadRequest,
            IdentityErrorCodes.EmailConfirmationFailed);
        await ApiClientExtensions.AssertProblemAsync(
            await LoginAsync(account.Email, Password),
            HttpStatusCode.Forbidden,
            AuthErrorCodes.SignInNotAllowed);

        await ConfirmEmailAsync(account);
        await ConfirmEmailAsync(account);

        await SignInAsync(account);
    }

    [Fact]
    public async Task Login_SetsTheRefreshCookie_AndRefreshReplacesIt()
    {
        var account = await RegisterConfirmedAsync();

        var login = await LoginAsync(account.Email, Password);
        var sessionEnd = Host.Clock.GetUtcNow().AddDays(14);
        AssertRefreshCookie(login, sessionEnd);
        var first = await ReadSessionAsync(login);

        Host.Clock.Advance(TimeSpan.FromMinutes(20));

        // The session still ends 14 days after the login.
        var refresh = await RefreshAsync(first.RefreshToken);
        AssertRefreshCookie(refresh, sessionEnd);
        var second = await ReadSessionAsync(refresh);

        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(CreateClient(second.AccessToken), Cart));
    }

    [Fact]
    public async Task ReplacedToken_WorksFor30Seconds_ThenRevokesTheWholeSession()
    {
        var first = await SignInAsync(await RegisterConfirmedAsync());
        await ReadSessionAsync(await RefreshAsync(first.RefreshToken));

        Host.Clock.Advance(TimeSpan.FromSeconds(30));
        var otherTab = await ReadSessionAsync(await RefreshAsync(first.RefreshToken));
        var newest = await ReadSessionAsync(await RefreshAsync(otherTab.RefreshToken));

        Host.Clock.Advance(TimeSpan.FromSeconds(1));
        await AssertRefreshRejectedAsync(first.RefreshToken);

        // The failed request has saved the revocation.
        await AssertRefreshRejectedAsync(newest.RefreshToken);
    }

    [Fact]
    public async Task ParallelRefreshes_BothSucceed_WithDifferentTokens()
    {
        var session = await SignInAsync(await RegisterConfirmedAsync());

        var responses = await Task.WhenAll(
            RefreshAsync(session.RefreshToken),
            RefreshAsync(session.RefreshToken));

        var first = await ReadSessionAsync(responses[0]);
        var second = await ReadSessionAsync(responses[1]);
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);

        await ReadSessionAsync(await RefreshAsync(first.RefreshToken));
        await ReadSessionAsync(await RefreshAsync(second.RefreshToken));
    }

    [Fact]
    public async Task ExpiredSession_IsRejected_AlthoughItWasRefreshed()
    {
        var session = await SignInAsync(await RegisterConfirmedAsync());

        Host.Clock.Advance(TimeSpan.FromDays(13));
        session = await ReadSessionAsync(await RefreshAsync(session.RefreshToken));

        Host.Clock.Advance(TimeSpan.FromDays(1));
        await AssertRefreshRejectedAsync(session.RefreshToken);
    }

    [Fact]
    public async Task Logout_EndsOnlyItsOwnSession()
    {
        var account = await RegisterConfirmedAsync();
        var session = await SignInAsync(account);
        var otherVisitor = await SignInAsync(account);

        var logout = await PostWithCookieAsync("/api/auth/logout", session.RefreshToken);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        AssertRefreshCookieCleared(logout);
        await AssertRefreshRejectedAsync(session.RefreshToken);

        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(CreateClient(otherVisitor.AccessToken), Cart));
        await ReadSessionAsync(await RefreshAsync(otherVisitor.RefreshToken));

        var withoutCookie = await Api.CreateClient().PostAsync("/api/auth/logout", content: null);
        Assert.Equal(HttpStatusCode.NoContent, withoutCookie.StatusCode);
    }

    [Fact]
    public async Task SwitchingAccounts_EndsTheOldSession_OnlyIfTheLoginSucceeds()
    {
        var old = await SignInAsync(await RegisterConfirmedAsync());
        var other = await RegisterConfirmedAsync();

        var failed = await LoginAsync(other.Email, WrongPassword, old.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        old = await ReadSessionAsync(await RefreshAsync(old.RefreshToken));

        var current = await ReadSessionAsync(await LoginAsync(other.Email, Password, old.RefreshToken));

        await AssertRefreshRejectedAsync(old.RefreshToken);
        await ReadSessionAsync(await RefreshAsync(current.RefreshToken));
    }

    [Fact]
    public async Task Me_ReturnsTheSignedInUser()
    {
        var account = await RegisterConfirmedAsync();

        var user = await CreateClient(await GetTokenAsync(account)).GetFromJsonAsync<CurrentUserDto>(Me);

        Assert.Equal(account.UserId, user!.Id);
        Assert.Equal(account.Email, user.Email);
        Assert.Equal("Test", user.FirstName);
        Assert.Equal("User", user.LastName);
        Assert.Equal([AppRoles.Customer], user.Roles);

        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(Api.CreateClient(), Me));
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

        var response = await PostConfirmationAsync(account, request.ConfirmationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task<HttpResponseMessage> PostConfirmationAsync(Account account, string token) =>
        Api.CreateClient().PostAsJsonAsync(
            "/api/auth/confirm-email",
            new { userId = account.UserId, token });

    private Task<HttpResponseMessage> LoginAsync(string email, string password, string? refreshToken = null) =>
        PostWithCookieAsync("/api/auth/login", refreshToken, new { email, password });

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken) =>
        PostWithCookieAsync("/api/auth/refresh", refreshToken);

    // Sent by hand: the Secure cookie is not returned over the test server's http.
    private Task<HttpResponseMessage> PostWithCookieAsync(string url, string? refreshToken, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);

        if (body is not null)
            request.Content = JsonContent.Create(body);

        if (refreshToken is not null)
            request.Headers.Add(HeaderNames.Cookie, $"{RefreshCookie}={refreshToken}");

        return Api.CreateClient().SendAsync(request);
    }

    private async Task<Session> SignInAsync(Account account) =>
        await ReadSessionAsync(await LoginAsync(account.Email, Password));

    private async Task<string> GetTokenAsync(Account account) =>
        (await SignInAsync(account)).AccessToken;

    /// <summary>
    /// Reads a successful login or refresh. The body must hold nothing but
    /// the access token and its expiry.
    /// </summary>
    private static async Task<Session> ReadSessionAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(["accessToken", "expiresAtUtc"], body.Select(property => property.Key));

        return new Session(
            body["accessToken"]!.GetValue<string>(),
            GetRefreshCookie(response).Value.ToString());
    }

    private static SetCookieHeaderValue GetRefreshCookie(HttpResponseMessage response)
    {
        var cookie = SetCookieHeaderValue.Parse(
            Assert.Single(response.Headers.GetValues(HeaderNames.SetCookie)));
        Assert.Equal(RefreshCookie, cookie.Name.ToString());

        return cookie;
    }

    private static void AssertRefreshCookie(HttpResponseMessage response, DateTimeOffset expires)
    {
        var cookie = GetRefreshCookie(response);

        Assert.True(cookie.HttpOnly);
        Assert.True(cookie.Secure);
        Assert.Equal(SameSiteMode.Strict, cookie.SameSite);
        Assert.Equal("/api/auth", cookie.Path.ToString());

        // The header has no fractions of a second.
        Assert.Equal(expires.ToUnixTimeSeconds(), cookie.Expires!.Value.ToUnixTimeSeconds());
    }

    private static void AssertRefreshCookieCleared(HttpResponseMessage response)
    {
        var cookie = GetRefreshCookie(response);

        Assert.Equal("", cookie.Value.ToString());
        Assert.Equal("/api/auth", cookie.Path.ToString());
        Assert.Equal(DateTimeOffset.UnixEpoch, cookie.Expires);
    }

    private async Task AssertRefreshRejectedAsync(string refreshToken)
    {
        var response = await RefreshAsync(refreshToken);

        await ApiClientExtensions.AssertProblemAsync(
            response,
            HttpStatusCode.Unauthorized,
            AuthErrorCodes.InvalidRefreshToken);
        AssertRefreshCookieCleared(response);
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
}
