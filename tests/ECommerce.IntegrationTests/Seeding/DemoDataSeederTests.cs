using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ECommerce.Api.Controllers;
using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.DTOs.Products;
using ECommerce.Domain.Constants;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;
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
using Microsoft.Net.Http.Headers;
using SkiaSharp;

namespace ECommerce.IntegrationTests.Seeding;

/// <summary>
/// Demo accounts, catalog, sign-in and masking through the real startup of the Api:
/// migrations, roles and then demo data. Every test uses its own, initially missing database.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class DemoDataSeederTests(SqlServerFixture sqlServer) : IDisposable
{
    private const string Password = "Demo-Test-Passw0rd!";

    private const string RealEmail = "nora.quill@mail.test";

    private readonly List<ApiFactory> _apis = [];

    public void Dispose() => _apis.ForEach(api => api.Dispose());

    [Fact]
    public async Task Enabled_CreatesUsableAccountsAndCatalogOnce_AndKeepsLaterChanges()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var api = Start(database, Enabled(Password));

        Assert.Equal(
            [
                "admin@demo.example: Admin, store: none",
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

        Assert.Equal(
            [
                "Haven Living / Furniture: 4",
                "Haven Living / Home Decor: 4",
                "Haven Living / Kitchen: 4",
                "Urban Thread / Clothing: 4",
                "Urban Thread / Fashion Accessories: 4",
                "Urban Thread / Footwear: 4",
                "Voltix / Audio: 4",
                "Voltix / Computer Accessories: 4",
                "Voltix / Smart Devices: 4"
            ],
            await DescribeCatalogAsync(api));

        var products = await ProductsAsync(api);
        Assert.All(products, product => Assert.True(product is { IsActive: true, IsBlocked: false }));
        Assert.Equal(36, products.Select(product => product.ImageUrl).Distinct().Count());
        Assert.Equal(4, products.Count(product => product.Quantity is >= 1 and <= 5));
        Assert.Equal(2, products.Count(product => product.Quantity == 0));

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

            var changed = await db.Products.OrderBy(product => product.Id).Take(3).ToListAsync();
            changed[0].Name = "Renamed product";
            changed[0].Description = "Changed by the seller.";
            changed[0].Price = 1.23m;
            changed[0].Quantity = 0;
            changed[1].IsBlocked = true;
            changed[2].IsActive = false;

            var audio = await db.Categories.SingleAsync(category => category.Name == "Audio");
            audio.Name = "Sound";
            audio.NormalizedName = "SOUND";
            await db.SaveChangesAsync();
            return true;
        });

        var changedProducts = await ProductsAsync(api);
        var changedCategories = await CategoriesAsync(api);

        var restarted = Start(database, Enabled("Another-Passw0rd!"));

        Assert.Equal(
            [
                "admin@demo.example: Admin, store: none",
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
        Assert.Equivalent(changedProducts, await ProductsAsync(restarted), strict: true);
        Assert.Equivalent(changedCategories, await CategoriesAsync(restarted), strict: true);
    }

    [Fact]
    public async Task ReplacedDemoImage_CreatesNoDuplicateOnRestart()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var api = Start(database, Enabled(Password));

        var product = await QueryAsync(api, db => db.Products
            .AsNoTracking()
            .FirstAsync(product => product.SellerProfile!.UserId == DemoAccounts.TechSeller.UserId));

        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/products/{product.Id}/image")
        {
            Content = new MultipartFormDataContent
            {
                {
                    new ByteArrayContent(TestImages.Create(SKEncodedImageFormat.Png, 20, 10)),
                    "file",
                    "photo.png"
                }
            }
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            await LoginAsync(api, DemoAccounts.TechSeller.Email));
        var client = api.CreateClient();
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var imageUrl = (await response.Content.ReadFromJsonAsync<ProductImageDto>())!.ImageUrl;

        // The demo image itself is not deleted, and its caching is unchanged.
        var demoImage = await client.GetAsync(product.ImageUrl);
        Assert.Equal(HttpStatusCode.OK, demoImage.StatusCode);
        Assert.Null(demoImage.Headers.CacheControl);

        var before = await ProductsAsync(api);
        Assert.Equal(36, before.Count);
        Assert.Equal(imageUrl, before.Single(item => item.Id == product.Id).ImageUrl);

        var restarted = Start(database, Enabled(Password));

        Assert.Equivalent(before, await ProductsAsync(restarted), strict: true);
    }

    [Fact]
    public async Task Disabled_CreatesNothing_AndEnabledLeavesUnrelatedDataUnchanged()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var disabled = Start(database);

        Assert.Empty(await DescribeUsersAsync(disabled));
        Assert.Empty(await ProductsAsync(disabled));
        Assert.Empty(await CategoriesAsync(disabled));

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

        // An existing category with another spelling, and a product in it.
        await QueryAsync(disabled, async db =>
        {
            db.Products.Add(new Product
            {
                Name = "Unrelated product",
                Description = "Not part of the demo catalog.",
                Price = 5m,
                Quantity = 1,
                Category = new Category { Name = "CLOTHING", NormalizedName = "CLOTHING" }
            });
            return await db.SaveChangesAsync();
        });

        var unrelatedProduct = Assert.Single(await ProductsAsync(disabled));

        var before = await UnrelatedUserAsync(disabled);
        var enabled = Start(database, Enabled(Password));

        // Every column, including the password hash and both stamps.
        Assert.Equivalent(before, await UnrelatedUserAsync(enabled), strict: true);
        Assert.False(before.EmailConfirmed);
        Assert.Equal(
            [
                "admin@demo.example: Admin, store: none",
                "customer@demo.example: Customer, store: none",
                "fashion@demo.example: Customer+Seller, store: Urban Thread",
                "home@demo.example: Customer+Seller, store: Haven Living",
                "tech@demo.example: , store: none"
            ],
            await DescribeUsersAsync(enabled));

        // Without the tech store the other two sellers still get their products.
        Assert.Equal(
            [
                "Haven Living / Furniture: 4",
                "Haven Living / Home Decor: 4",
                "Haven Living / Kitchen: 4",
                "Urban Thread / CLOTHING: 4",
                "Urban Thread / Fashion Accessories: 4",
                "Urban Thread / Footwear: 4",
                "none / CLOTHING: 1"
            ],
            await DescribeCatalogAsync(enabled));
        Assert.Equal(6, (await CategoriesAsync(enabled)).Count);
        Assert.Equivalent(
            unrelatedProduct,
            (await ProductsAsync(enabled)).Single(product => product.Id == unrelatedProduct.Id),
            strict: true);

        static Task<ApplicationUser> UnrelatedUserAsync(WebApplicationFactory<ProductsController> api) =>
            QueryAsync(api, db => db.Users.AsNoTracking().SingleAsync(user => user.Email == "tech@demo.example"));
    }

    [Fact]
    public async Task BannedSellerAndDeletedStore_GetNoProductsOnRestart()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var api = Start(database, Enabled(Password));

        await QueryAsync(api, async db =>
        {
            // A banned seller whose products were never created.
            var fashionStoreId = await StoreIdAsync(db, DemoAccounts.FashionSeller);
            await db.Products
                .Where(product => product.SellerProfileId == fashionStoreId)
                .ExecuteDeleteAsync();
            await db.Users
                .Where(user => user.Id == DemoAccounts.FashionSeller.UserId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.IsSellerBanned, true));

            // Deleting a store deactivates and detaches its products.
            var homeStoreId = await StoreIdAsync(db, DemoAccounts.HomeSeller);
            await db.Products
                .Where(product => product.SellerProfileId == homeStoreId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(product => product.IsActive, false)
                    .SetProperty(product => product.SellerProfileId, (int?)null));
            await db.SellerProfiles.Where(store => store.Id == homeStoreId).ExecuteDeleteAsync();
            return true;
        });

        var before = await ProductsAsync(api);
        Assert.Equal(24, before.Count);

        var restarted = Start(database, Enabled(Password));

        Assert.Equivalent(before, await ProductsAsync(restarted), strict: true);

        static Task<int> StoreIdAsync(ECommerceDbContext db, DemoAccount seller) =>
            db.SellerProfiles
                .Where(store => store.UserId == seller.UserId)
                .Select(store => store.Id)
                .SingleAsync();
    }

    [Fact]
    public async Task DemoAdmin_IsAddedToADatabaseWithTheOtherAccounts_AndHasNoKnownPassword()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var api = Start(database, Enabled(Password));

        // As created before the demo admin existed.
        Assert.Equal(1, await QueryAsync(api, db => db.Users
            .Where(user => user.Id == DemoAccounts.Admin.UserId)
            .ExecuteDeleteAsync()));
        var before = await OtherUsersAsync(api);
        Assert.Equal(4, before.Count);

        var restarted = Start(database, Enabled(Password));

        Assert.Contains("admin@demo.example: Admin, store: none", await DescribeUsersAsync(restarted));
        Assert.Equivalent(before, await OtherUsersAsync(restarted), strict: true);
        Assert.Equal(4, await QueryAsync(restarted, db => db.Carts.CountAsync()));

        await ApiClientExtensions.AssertProblemAsync(
            await restarted.CreateClient().PostAsJsonAsync(
                "/api/auth/login",
                new { email = DemoAccounts.Admin.Email, password = Password }),
            HttpStatusCode.Unauthorized,
            AuthErrorCodes.InvalidCredentials);

        static Task<List<ApplicationUser>> OtherUsersAsync(WebApplicationFactory<ProductsController> api) =>
            QueryAsync(api, db => db.Users
                .AsNoTracking()
                .Where(user => user.Id != DemoAccounts.Admin.UserId)
                .OrderBy(user => user.Id)
                .ToListAsync());
    }

    [Fact]
    public async Task DemoLogin_SignsInToEveryAccount_AlsoWhileItIsLockedOut()
    {
        var api = Start(
            sqlServer.CreateConnectionString("DemoData"),
            [.. Enabled(Password), ("RateLimiting:LoginPerMinute", "1000")]);

        Assert.Equal(5, await QueryAsync(api, db => db.Users.ExecuteUpdateAsync(setters =>
            setters.SetProperty(user => user.LockoutEnd, DateTimeOffset.UtcNow.AddDays(1)))));
        await ApiClientExtensions.AssertProblemAsync(
            await api.CreateClient().PostAsJsonAsync(
                "/api/auth/login",
                new { email = DemoAccounts.Customer.Email, password = Password }),
            HttpStatusCode.Forbidden,
            AuthErrorCodes.AccountLocked);

        (string Name, DemoAccount Account, string[] Roles)[] accounts =
        [
            ("customer", DemoAccounts.Customer, [AppRoles.Customer]),
            ("techSeller", DemoAccounts.TechSeller, [AppRoles.Customer, AppRoles.Seller]),
            ("fashionSeller", DemoAccounts.FashionSeller, [AppRoles.Customer, AppRoles.Seller]),
            ("homeSeller", DemoAccounts.HomeSeller, [AppRoles.Customer, AppRoles.Seller]),
            ("admin", DemoAccounts.Admin, [AppRoles.Admin])
        ];
        string? previousCookie = null;

        foreach (var (name, account, roles) in accounts)
        {
            var (token, cookie) = await DemoLoginAsync(api, name, previousCookie);

            var me = await CreateClient(api, token).GetFromJsonAsync<CurrentUserDto>("/api/auth/me");
            Assert.Equal(account.UserId, me!.Id);
            Assert.Equal(roles, me.Roles.Order());

            // The roles of the token itself decide what it may do.
            Assert.Equal(
                roles.Contains(AppRoles.Admin) ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
                (await CreateClient(api, token).GetAsync("/api/admin/users")).StatusCode);

            // Switching accounts has ended the browser's previous session.
            if (previousCookie is not null)
            {
                await ApiClientExtensions.AssertProblemAsync(
                    await PostAsync(api, "/api/auth/refresh", previousCookie),
                    HttpStatusCode.Unauthorized,
                    AuthErrorCodes.InvalidRefreshToken);
            }

            previousCookie = cookie;
        }

        Assert.Equal(
            HttpStatusCode.OK,
            (await PostAsync(api, "/api/auth/refresh", previousCookie)).StatusCode);

        foreach (var body in new[] { """{"account":"unknown"}""", """{"account":"4"}""", "{}" })
        {
            await ApiClientExtensions.AssertProblemAsync(
                await PostAsync(api, "/api/auth/demo-login", cookie: null, body),
                HttpStatusCode.BadRequest,
                AuthErrorCodes.UnknownDemoAccount);
        }

        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await PostAsync(api, "/api/auth/demo-login", cookie: null, """{"account":4}""")).StatusCode);
    }

    [Fact]
    public async Task DemoMode_MasksRealUsersForAdmins_AndHidesThemFromSearch()
    {
        var api = Start(sqlServer.CreateConnectionString("DemoData"), Enabled(Password));
        var (realUserId, realOrderId) = await SeedRealSellerWithOrderAsync(api);
        var demoOrderId = await SeedOrderAsync(api, DemoAccounts.Customer.UserId);
        var admin = CreateClient(api, (await DemoLoginAsync(api, "admin")).AccessToken);

        Assert.True(await GetDemoStatusAsync(api));

        const string masked = "n***@*** N*** Q***";
        const string demoCustomer = "customer@demo.example Emma Carter";

        var orders = await GetItemsAsync(admin, "/api/admin/orders");
        Assert.Equal(masked, Customer(orders.Single(order => Id(order) == realOrderId)));
        Assert.Equal(demoCustomer, Customer(orders.Single(order => Id(order) == demoOrderId)));

        Assert.Equal(masked, Customer(await GetOrderAsync(admin, realOrderId)));
        Assert.Equal(demoCustomer, Customer(await GetOrderAsync(admin, demoOrderId)));

        var sellers = (await admin.GetFromJsonAsync<JsonArray>("/api/admin/sellerprofiles"))!;
        Assert.Equal(masked, Owner(sellers, realUserId));
        Assert.Equal("tech@demo.example Daniel Brooks", Owner(sellers, DemoAccounts.TechSeller.UserId));

        var users = await GetItemsAsync(admin, "/api/admin/users");
        Assert.Equal(masked, User(users.Single(user => (string?)user["id"] == realUserId)));
        Assert.Equal(demoCustomer, User(users.Single(user =>
            (string?)user["id"] == DemoAccounts.Customer.UserId)));

        foreach (var search in new[] { RealEmail, "nora.quill", "Nora", "Quill", "Nora Quill" })
        {
            var query = $"?search={Uri.EscapeDataString(search)}";
            Assert.Empty(await GetItemsAsync(admin, "/api/admin/orders" + query));
            Assert.Empty(await GetItemsAsync(admin, "/api/admin/users" + query));
        }

        var byId = Assert.Single(await GetItemsAsync(admin, $"/api/admin/orders?search={realOrderId}"));
        Assert.Equal(realOrderId, Id(byId));
        Assert.Equal(masked, Customer(byId));

        var byDemoEmail = Assert.Single(
            await GetItemsAsync(admin, "/api/admin/orders?search=customer@demo.example"));
        Assert.Equal(demoOrderId, Id(byDemoEmail));
        Assert.Equal(demoCustomer, User(Assert.Single(
            await GetItemsAsync(admin, "/api/admin/users?search=Emma%20Carter"))));
    }

    [Fact]
    public async Task OutsideDemoMode_NoDemoSignInWorks_AndNothingIsMasked()
    {
        var database = sqlServer.CreateConnectionString("DemoData");
        var enabled = Start(database, Enabled(Password));
        var (realUserId, realOrderId) = await SeedRealSellerWithOrderAsync(enabled);
        var (demoAdminToken, demoAdminCookie) = await DemoLoginAsync(enabled, "admin");

        var disabled = Start(database);

        Assert.False(await GetDemoStatusAsync(disabled));

        // An invalid body does not reveal the endpoint either.
        foreach (var body in new[] { """{"account":"admin"}""", """{"account":4}""", "" })
        {
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await PostAsync(disabled, "/api/auth/demo-login", cookie: null, body)).StatusCode);
        }

        // Demo admin sessions from before the switch would see the real data.
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await CreateClient(disabled, demoAdminToken).GetAsync("/api/admin/users")).StatusCode);
        await ApiClientExtensions.AssertProblemAsync(
            await PostAsync(disabled, "/api/auth/refresh", demoAdminCookie),
            HttpStatusCode.Unauthorized,
            AuthErrorCodes.InvalidRefreshToken);

        const string readable = $"{RealEmail} Nora Quill";
        var admin = disabled.CreateClientFor(realUserId, AppRoles.Admin);

        Assert.Equal(readable, Customer(Assert.Single(
            await GetItemsAsync(admin, $"/api/admin/orders?search={RealEmail}"))));
        Assert.Equal(readable, Customer(await GetOrderAsync(admin, realOrderId)));
        Assert.Equal(readable, Owner(
            (await admin.GetFromJsonAsync<JsonArray>("/api/admin/sellerprofiles"))!,
            realUserId));
        Assert.Equal(readable, User(Assert.Single(
            await GetItemsAsync(admin, "/api/admin/users?search=Nora%20Quill"))));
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

    private static Task<List<Product>> ProductsAsync(WebApplicationFactory<ProductsController> api) =>
        QueryAsync(api, db => db.Products.AsNoTracking().OrderBy(product => product.Id).ToListAsync());

    private static Task<List<Category>> CategoriesAsync(WebApplicationFactory<ProductsController> api) =>
        QueryAsync(api, db => db.Categories.AsNoTracking().OrderBy(category => category.Id).ToListAsync());

    /// <summary>The number of products in the database by store and category.</summary>
    private static Task<List<string>> DescribeCatalogAsync(WebApplicationFactory<ProductsController> api) =>
        QueryAsync(api, async db =>
        {
            var products = await db.Products
                .AsNoTracking()
                .Include(product => product.Category)
                .Include(product => product.SellerProfile)
                .ToListAsync();

            return products
                .GroupBy(product => $"{product.SellerProfile?.StoreName ?? "none"} / {product.Category.Name}")
                .Select(group => $"{group.Key}: {group.Count()}")
                .Order(StringComparer.Ordinal)
                .ToList();
        });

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

    /// <summary>A user who is not a demo account, with a store and an own order.</summary>
    private static async Task<(string UserId, int OrderId)> SeedRealSellerWithOrderAsync(
        WebApplicationFactory<ProductsController> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var user = new ApplicationUser
        {
            UserName = RealEmail,
            Email = RealEmail,
            FirstName = "Nora",
            LastName = "Quill"
        };
        Assert.True((await scope.ServiceProvider
            .GetRequiredService<UserManager<ApplicationUser>>()
            .CreateAsync(user, "Real-Test-Passw0rd!")).Succeeded);

        await QueryAsync(api, db =>
        {
            db.SellerProfiles.Add(new SellerProfile
            {
                UserId = user.Id,
                StoreName = "Real store",
                Description = "Not a demo store.",
                CreatedAt = DateTime.UtcNow
            });
            return db.SaveChangesAsync();
        });

        return (user.Id, await SeedOrderAsync(api, user.Id));
    }

    private static Task<int> SeedOrderAsync(WebApplicationFactory<ProductsController> api, string userId) =>
        QueryAsync(api, async db =>
        {
            var order = new Order
            {
                UserId = userId,
                Status = OrderStatus.Pending,
                PaymentStatus = OrderPaymentStatus.Unpaid,
                TotalAmount = 10m,
                CreatedAt = DateTimeOffset.UtcNow,
                ReservationExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(30)
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            return order.Id;
        });

    private static async Task<(string AccessToken, string Cookie)> DemoLoginAsync(
        WebApplicationFactory<ProductsController> api,
        string account,
        string? cookie = null)
    {
        var response = await PostAsync(
            api,
            "/api/auth/demo-login",
            cookie,
            $$"""{"account":"{{account}}"}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var refreshCookie = SetCookieHeaderValue.Parse(
            Assert.Single(response.Headers.GetValues(HeaderNames.SetCookie)));
        Assert.Equal("refresh_token", refreshCookie.Name.ToString());
        Assert.True(refreshCookie.HttpOnly);

        return (
            (await response.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken,
            $"{refreshCookie.Name}={refreshCookie.Value}");
    }

    // The cookie is sent by hand: it is Secure and the test server uses http.
    private static Task<HttpResponseMessage> PostAsync(
        WebApplicationFactory<ProductsController> api,
        string url,
        string? cookie,
        string? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);

        if (body is not null)
            request.Content = ApiClientExtensions.Json(body);

        if (cookie is not null)
            request.Headers.Add(HeaderNames.Cookie, cookie);

        return api.CreateClient().SendAsync(request);
    }

    private static HttpClient CreateClient(WebApplicationFactory<ProductsController> api, string accessToken)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private static async Task<bool> GetDemoStatusAsync(WebApplicationFactory<ProductsController> api) =>
        (await api.CreateClient().GetFromJsonAsync<JsonObject>("/api/demo"))!["enabled"]!.GetValue<bool>();

    private static async Task<List<JsonObject>> GetItemsAsync(HttpClient client, string url) =>
        (await client.GetFromJsonAsync<JsonObject>(url))!["items"]!
            .AsArray()
            .Select(item => item!.AsObject())
            .ToList();

    private static async Task<JsonObject> GetOrderAsync(HttpClient client, int id) =>
        (await client.GetFromJsonAsync<JsonObject>($"/api/admin/orders/{id}"))!;

    private static int Id(JsonObject item) => item["id"]!.GetValue<int>();

    private static string User(JsonObject user) =>
        $"{user["email"]} {user["firstName"]} {user["lastName"]}";

    private static string Customer(JsonObject order) =>
        $"{order["customerEmail"]} {order["customerFirstName"]} {order["customerLastName"]}";

    private static string Owner(JsonArray sellers, string userId)
    {
        var seller = sellers.Single(seller => (string?)seller!["userId"] == userId)!;
        return $"{seller["ownerEmail"]} {seller["ownerFirstName"]} {seller["ownerLastName"]}";
    }

    private static async Task<string> LoginAsync(WebApplicationFactory<ProductsController> api, string email)
    {
        var response = await api.CreateClient().PostAsJsonAsync(
            "/api/auth/login",
            new { email, password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
    }
}
