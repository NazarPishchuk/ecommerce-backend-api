using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ECommerce.Api.Controllers;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Infrastructure.Identity;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Seeding;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ECommerce.IntegrationTests.Seeding;

/// <summary>
/// Demo accounts through the real startup of the Api: migrations, roles and
/// then demo data. Every test uses its own, initially missing database.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class DemoDataSeederTests(SqlServerFixture sqlServer) : IDisposable
{
    private const string Password = "Demo-Test-Passw0rd!";

    private readonly List<ApiFactory> _apis = [];

    public void Dispose() => _apis.ForEach(api => api.Dispose());

    [Fact]
    public async Task Enabled_CreatesUsableAccountsOnce_AndKeepsLaterChanges()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var api = Start(database, Enabled(Password));

        Assert.Equal(
            [
                "customer@demo.example: Customer, store: none",
                "fashion@demo.example: Customer+Seller, store: Urban Thread",
                "home@demo.example: Customer+Seller, store: Haven Living",
                "tech@demo.example: Customer+Seller, store: Voltix"
            ],
            await DescribeUsersAsync(api));

        await QueryAsync(api, async db =>
        {
            Assert.All(await db.Users.ToListAsync(), user =>
            {
                Assert.True(user.EmailConfirmed);
                Assert.False(user.IsSellerBanned);
            });
            Assert.Equal(4, await db.Carts.CountAsync());
            Assert.Empty(await db.OutboxMessages.ToListAsync());
            return true;
        });

        await LoginAsync(api, DemoAccounts.Customer.Email);
        var token = await LoginAsync(api, DemoAccounts.TechSeller.Email);

        var mine = new HttpRequestMessage(HttpMethod.Get, "/api/products/mine");
        mine.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await api.CreateClient().SendAsync(mine)).StatusCode);

        await QueryAsync(api, async db =>
        {
            await db.SellerProfiles
                .Where(profile => profile.UserId == DemoAccounts.TechSeller.UserId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(profile => profile.StoreName, "Renamed"));
            await db.Users
                .Where(user => user.Id == DemoAccounts.TechSeller.UserId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.TokenVersion, 7));
            return true;
        });

        var restarted = Start(database, Enabled("Another-Passw0rd!"));

        Assert.Equal(
            [
                "customer@demo.example: Customer, store: none",
                "fashion@demo.example: Customer+Seller, store: Urban Thread",
                "home@demo.example: Customer+Seller, store: Haven Living",
                "tech@demo.example: Customer+Seller, store: Renamed"
            ],
            await DescribeUsersAsync(restarted));
        Assert.Equal(4, await QueryAsync(restarted, db => db.Carts.CountAsync()));
        Assert.Equal(7, await QueryAsync(restarted, db => db.Users
            .Where(user => user.Id == DemoAccounts.TechSeller.UserId)
            .Select(user => user.TokenVersion)
            .SingleAsync()));
        await LoginAsync(restarted, DemoAccounts.TechSeller.Email);
    }

    [Fact]
    public async Task Disabled_CreatesNothing_AndEnabledLeavesAnUnrelatedUserUnchanged()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var disabled = Start(database);

        Assert.Empty(await DescribeUsersAsync(disabled));

        await using (var scope = disabled.Services.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider
                .GetRequiredService<UserManager<ApplicationUser>>()
                .CreateAsync(
                    new ApplicationUser
                    {
                        UserName = "tech@demo.example",
                        Email = "tech@demo.example",
                        FirstName = "Unrelated",
                        LastName = "User"
                    },
                    "Unrelated-Passw0rd!");
            Assert.True(created.Succeeded);
        }

        var before = await UnrelatedUserAsync(disabled);
        var enabled = Start(database, Enabled(Password));

        // Every column, including the password hash and both stamps.
        Assert.Equivalent(before, await UnrelatedUserAsync(enabled), strict: true);
        Assert.False(before.EmailConfirmed);
        Assert.Equal(
            [
                "customer@demo.example: Customer, store: none",
                "fashion@demo.example: Customer+Seller, store: Urban Thread",
                "home@demo.example: Customer+Seller, store: Haven Living",
                "tech@demo.example: , store: none"
            ],
            await DescribeUsersAsync(enabled));

        static Task<ApplicationUser> UnrelatedUserAsync(WebApplicationFactory<ProductsController> api) =>
            QueryAsync(api, db => db.Users.AsNoTracking().SingleAsync(user => user.Email == "tech@demo.example"));
    }

    [Fact]
    public void EnabledWithoutPassword_StopsStartup()
    {
        var api = Create("Server=unused.test", migrate: false, Enabled(" "));

        var exception = Assert.Throws<OptionsValidationException>(() => api.CreateClient());
        Assert.Contains("DemoData:Password", exception.Message);
    }

    private static (string Key, string Value)[] Enabled(string password) =>
        [("DemoData:Enabled", "true"), ("DemoData:Password", password)];

    private WebApplicationFactory<ProductsController> Start(
        string connectionString,
        params (string Key, string Value)[] settings)
    {
        var api = Create(connectionString, migrate: true, settings);
        _ = api.Server;
        return api;
    }

    private WebApplicationFactory<ProductsController> Create(
        string connectionString,
        bool migrate,
        params (string Key, string Value)[] settings)
    {
        var api = new ApiFactory(connectionString);
        _apis.Add(api);

        return api.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:ApplyMigrationsOnStartup", migrate.ToString());

            foreach (var (key, value) in settings)
                builder.UseSetting(key, value);
        });
    }

    private static async Task<T> QueryAsync<T>(
        WebApplicationFactory<ProductsController> api,
        Func<ECommerceDbContext, Task<T>> query)
    {
        await using var scope = api.Services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<ECommerceDbContext>());
    }

    /// <summary>Every user in the database with all roles and stores, by email.</summary>
    private static Task<List<string>> DescribeUsersAsync(WebApplicationFactory<ProductsController> api) =>
        QueryAsync(api, async db =>
        {
            var roles = await (
                from userRole in db.UserRoles
                join role in db.Roles on userRole.RoleId equals role.Id
                select new { userRole.UserId, role.Name }).ToListAsync();
            var stores = await db.SellerProfiles.ToListAsync();
            var users = await db.Users.OrderBy(user => user.Email).ToListAsync();

            return users.Select(user =>
            {
                var userRoles = roles.Where(role => role.UserId == user.Id).Select(role => role.Name).Order();
                var store = stores.SingleOrDefault(store => store.UserId == user.Id)?.StoreName ?? "none";
                return $"{user.Email}: {string.Join('+', userRoles)}, store: {store}";
            }).ToList();
        });

    private static async Task<string> LoginAsync(WebApplicationFactory<ProductsController> api, string email)
    {
        var response = await api.CreateClient().PostAsJsonAsync(
            "/api/auth/login",
            new { email, password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
    }
}
