using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// Asserts the status and the business error code (null for errors
    /// without one). Returns the problem body for further checks.
    /// </summary>
    public static async Task<JsonObject> AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string? code)
    {
        Assert.Equal(status, response.StatusCode);

        var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(code, problem["code"]?.GetValue<string>());

        return problem;
    }

    /// <summary>Asserts a 400 whose only invalid field is <paramref name="field"/>.</summary>
    public static async Task AssertInvalidFieldAsync(HttpResponseMessage response, string field)
    {
        var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, code: null);

        Assert.Equal(field, Assert.Single(problem["errors"]!.AsObject()).Key);
    }
}
