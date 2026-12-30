using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ECommerce.Application.Authorization;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Cors;

/// <summary>
/// CORS policy of the real Api pipeline. No request here reaches a database
/// or a broker.
/// </summary>
public sealed class CorsTests : IDisposable
{
    private const string AllowedOrigin = "https://shop.example.test";
    private const string OtherOrigin = "https://other.example.test";
    private const string Protected = "/api/orders";

    private const string AllowOrigin = "Access-Control-Allow-Origin";

    private readonly ApiFactory _api = new("Server=unused.test");

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Preflight_Succeeds_WithoutUsingRateLimitPermits()
    {
        var client = CreateApi(
            ("Cors:AllowedOrigins:0", AllowedOrigin),
            ("RateLimiting:GlobalPerMinute", "1")).CreateClient();

        for (var request = 1; request <= 3; request++)
        {
            var preflight = await client.SendAsync(Preflight(AllowedOrigin));

            Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
            Assert.Equal(AllowedOrigin, Header(preflight, AllowOrigin));
            Assert.Equal(
                ["DELETE", "GET", "PATCH", "POST", "PUT"],
                List(preflight, "Access-Control-Allow-Methods"));
            Assert.Equal(
                ["Authorization", "Content-Type"],
                List(preflight, "Access-Control-Allow-Headers"));
            Assert.False(preflight.Headers.Contains("Access-Control-Allow-Credentials"));
        }

        // The only permit is still available for the first real request.
        var unauthorized = await client.SendAsync(Request(HttpMethod.Get, Protected, AllowedOrigin));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(AllowedOrigin, Header(unauthorized, AllowOrigin));

        var limited = await client.SendAsync(Request(HttpMethod.Get, Protected, AllowedOrigin));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(AllowedOrigin, Header(limited, AllowOrigin));
        Assert.Equal("Retry-After", Header(limited, "Access-Control-Expose-Headers"));
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task ErrorResponses_AreReadableByAllowedOrigin()
    {
        var api = CreateApi(("Cors:AllowedOrigins:0", AllowedOrigin));
        var client = api.CreateClient();

        var malformed = Request(HttpMethod.Post, "/api/auth/login", AllowedOrigin);
        malformed.Content = new StringContent("{", Encoding.UTF8, "application/json");

        var forbidden = Request(HttpMethod.Get, "/api/admin/sellerprofiles", AllowedOrigin);
        forbidden.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            api.Services.GetRequiredService<IJwtTokenGenerator>()
                .GenerateToken("user", "user@example.test", [AppRoles.Customer], tokenVersion: 0)
                .AccessToken);

        // The category service stub fails on every call.
        var failing = Request(HttpMethod.Get, "/api/categories/1", AllowedOrigin);

        await AssertReadableAsync(malformed, HttpStatusCode.BadRequest);
        await AssertReadableAsync(forbidden, HttpStatusCode.Forbidden);
        await AssertReadableAsync(failing, HttpStatusCode.InternalServerError);

        async Task AssertReadableAsync(HttpRequestMessage request, HttpStatusCode status)
        {
            var response = await client.SendAsync(request);

            Assert.Equal(status, response.StatusCode);
            Assert.Equal(AllowedOrigin, Header(response, AllowOrigin));
        }
    }

    [Fact]
    public async Task DisallowedOrigin_GetsNoAllowOriginHeader()
    {
        var client = CreateApi(("Cors:AllowedOrigins:0", AllowedOrigin)).CreateClient();

        var preflight = await client.SendAsync(Preflight(OtherOrigin));
        var response = await client.SendAsync(Request(HttpMethod.Get, Protected, OtherOrigin));

        Assert.False(preflight.Headers.Contains(AllowOrigin));
        Assert.False(response.Headers.Contains(AllowOrigin));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ProductionWithoutOrigins_DeniesCrossOriginAccess_ButServesRequests()
    {
        var client = CreateApi()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Production"))
            .CreateClient();

        var preflight = await client.SendAsync(Preflight("http://localhost:5173"));
        var crossOrigin = await client.SendAsync(Request(HttpMethod.Get, Protected, "http://localhost:5173"));
        var ordinary = await client.GetAsync("/health/live");
        var ordinaryApi = await client.GetAsync(Protected);

        Assert.False(preflight.Headers.Contains(AllowOrigin));
        Assert.False(crossOrigin.Headers.Contains(AllowOrigin));
        Assert.Equal(HttpStatusCode.Unauthorized, crossOrigin.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ordinary.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, ordinaryApi.StatusCode);
    }

    [Theory]
    [InlineData("Cors:AllowedOrigins:0", "*")]
    [InlineData("Cors:AllowedOrigins:0", "https://*.example.test")]
    [InlineData("Cors:AllowedOrigins:0", "https://shop.example.test/")]
    [InlineData("Cors:AllowedOrigins:0", "https://shop.example.test/path")]
    [InlineData("Cors:AllowedOrigins:0", "ftp://shop.example.test")]
    [InlineData("Cors:AllowedOrigins:0", " ")]
    [InlineData("Cors:AllowedOrigins", "https://shop.example.test")]
    public void InvalidOrigins_StopStartup(string key, string value)
    {
        var api = CreateApi((key, value));

        var exception = Assert.Throws<InvalidOperationException>(() => api.CreateClient());
        Assert.Contains("Cors:AllowedOrigins", exception.Message);
    }

    private WebApplicationFactory<ECommerce.Api.Controllers.ProductsController> CreateApi(
        params (string Key, string Value)[] settings) =>
        _api.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
                builder.UseSetting(key, value);

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(ServiceStub.Create<IIdentityService>(
                    (nameof(IIdentityService.GetTokenVersionAsync), Task.FromResult(Result<int>.Success(0)))));
                services.AddSingleton(ServiceStub.Create<ICategoryService>());
            });
        });

    private static HttpRequestMessage Request(HttpMethod method, string url, string origin)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("Origin", origin);
        return request;
    }

    private static HttpRequestMessage Preflight(string origin)
    {
        var request = Request(HttpMethod.Options, Protected, origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        return request;
    }

    private static string Header(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.GetValues(name));

    private static string[] List(HttpResponseMessage response, string name) =>
        Header(response, name).Split(',', StringSplitOptions.TrimEntries).Order().ToArray();
}
