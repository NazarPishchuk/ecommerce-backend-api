using System.Net;
using ECommerce.Api.Controllers;
using ECommerce.Application.Authorization;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Auth;

/// <summary>
/// Role checks of the real Api pipeline with real JWTs. Each token has every
/// role except the required one. Requests are refused before model binding,
/// so they need no body, existing ids or database.
/// </summary>
public sealed class RoleAuthorizationTests(RoleAuthorizationTests.StubbedApi api)
    : IClassFixture<RoleAuthorizationTests.StubbedApi>
{
    [Theory]
    [InlineData("GET", "/api/admin/orders")]
    [InlineData("GET", "/api/admin/products")]
    [InlineData("GET", "/api/admin/products/1")]
    [InlineData("GET", "/api/admin/users")]
    [InlineData("GET", "/api/admin/dashboard")]
    [InlineData("PATCH", "/api/admin/sellerprofiles/1/ban")]
    [InlineData("PATCH", "/api/products/1/block")]
    [InlineData("PATCH", "/api/products/1/unblock")]
    [InlineData("POST", "/api/categories")]
    [InlineData("PUT", "/api/categories/1")]
    [InlineData("DELETE", "/api/categories/1")]
    public Task AdminEndpoint_RefusesCustomersAndSellers(string method, string url) =>
        AssertForbiddenAsync(method, url, AppRoles.Customer, AppRoles.Seller);

    [Theory]
    [InlineData("GET", "/api/products/mine")]
    [InlineData("GET", "/api/products/1/mine")]
    [InlineData("POST", "/api/products")]
    [InlineData("PUT", "/api/products/1")]
    [InlineData("PATCH", "/api/products/1/stock")]
    [InlineData("PATCH", "/api/products/1/activate")]
    [InlineData("PATCH", "/api/products/1/deactivate")]
    [InlineData("PATCH", "/api/seller/orders/1/confirm")]
    [InlineData("PUT", "/api/sellerprofiles")]
    [InlineData("DELETE", "/api/sellerprofiles")]
    public Task SellerEndpoint_RefusesCustomersAndAdmins(string method, string url) =>
        AssertForbiddenAsync(method, url, AppRoles.Customer, AppRoles.Admin);

    private async Task AssertForbiddenAsync(string method, string url, params string[] roles)
    {
        using var client = api.Factory.CreateClientFor("user", roles);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>One Api for all cases; every user has token version 0.</summary>
    public sealed class StubbedApi : IDisposable
    {
        private readonly ApiFactory _api = new("Server=unused.test");

        public StubbedApi() =>
            Factory = _api.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services =>
                    services.AddSingleton(ServiceStub.Create<IIdentityService>(
                        (nameof(IIdentityService.GetTokenVersionAsync),
                            Task.FromResult(Result<int>.Success(0)))))));

        public WebApplicationFactory<ProductsController> Factory { get; }

        public void Dispose() => _api.Dispose();
    }
}
