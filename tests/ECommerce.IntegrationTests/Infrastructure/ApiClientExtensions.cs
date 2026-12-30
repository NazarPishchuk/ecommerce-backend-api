using System.Net.Http.Headers;
using System.Text;
using ECommerce.Api.Controllers;
using ECommerce.Application.Interfaces;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace ECommerce.IntegrationTests.Infrastructure;

public static class ApiClientExtensions
{
    /// <summary>
    /// A client with a token for an existing user whose token version is
    /// still 0, as for every user seeded by <see cref="ApiTestHost"/>.
    /// </summary>
    public static HttpClient CreateClientFor(
        this WebApplicationFactory<ProductsController> api,
        string userId,
        params string[] roles)
    {
        var token = api.Services
            .GetRequiredService<IJwtTokenGenerator>()
            .GenerateToken(userId, $"{userId}@example.test", roles, tokenVersion: 0);

        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token.AccessToken);

        return client;
    }

    /// <summary>Raw JSON, so numbers are sent exactly as written.</summary>
    public static StringContent Json(string json) =>
        new(json, Encoding.UTF8, "application/json");
}
