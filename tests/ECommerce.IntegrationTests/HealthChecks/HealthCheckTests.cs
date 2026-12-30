using System.Net;
using System.Net.Http.Headers;
using ECommerce.Application.Interfaces;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ECommerce.IntegrationTests.HealthChecks;

/// <summary>
/// Health endpoints of the real Api pipeline. Only the checks themselves are
/// stubbed; their registrations (tags, failure statuses, timeouts) are the
/// Api's own. No request here reaches a database or a broker.
/// </summary>
public sealed class HealthCheckTests : IDisposable
{
    private const string Secret = "Server=sql.internal;Password=planted-secret";

    private readonly StubCheck _database = new();
    private readonly StubCheck _rabbitMq = new();
    private readonly ApiFactory _api = new("Server=unused.test");
    private readonly IServiceProvider _services;
    private readonly HttpClient _client;
    private int _identityLookups;

    public HealthCheckTests()
    {
        var factory = _api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<HealthCheckServiceOptions>(options =>
            {
                options.Registrations.Single(check => check.Name == "database").Factory = _ => _database;
                options.Registrations.Single(check => check.Name == "rabbitmq").Factory = _ => _rabbitMq;
            });

            // Resolved by JWT validation to look the token version up.
            services.AddScoped<IIdentityService>(_ =>
            {
                Interlocked.Increment(ref _identityLookups);
                throw new InvalidOperationException("The database is unavailable.");
            });
        }));

        _client = factory.CreateClient();
        _services = factory.Services;
    }

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Live_ReturnsHealthy_WithoutCheckingDependencies()
    {
        _database.Fails = true;
        _rabbitMq.Fails = true;

        var response = await _client.GetAsync("/health/live");

        await AssertResponseAsync(response, HttpStatusCode.OK, """{"status":"Healthy"}""");
        Assert.Equal(0, _database.Calls);
        Assert.Equal(0, _rabbitMq.Calls);
    }

    [Theory]
    [InlineData(false, false, HttpStatusCode.OK,
        """{"status":"Healthy","checks":{"database":"Healthy","rabbitmq":"Healthy"}}""")]
    [InlineData(false, true, HttpStatusCode.OK,
        """{"status":"Degraded","checks":{"database":"Healthy","rabbitmq":"Degraded"}}""")]
    [InlineData(true, false, HttpStatusCode.ServiceUnavailable,
        """{"status":"Unhealthy","checks":{"database":"Unhealthy","rabbitmq":"Healthy"}}""")]
    [InlineData(true, true, HttpStatusCode.ServiceUnavailable,
        """{"status":"Unhealthy","checks":{"database":"Unhealthy","rabbitmq":"Degraded"}}""")]
    public async Task Ready_MapsDependencyFailures_WithoutLeakingDetails(
        bool databaseFails,
        bool rabbitMqFails,
        HttpStatusCode status,
        string body)
    {
        _database.Fails = databaseFails;
        _rabbitMq.Fails = rabbitMqFails;

        var response = await _client.GetAsync("/health/ready");

        // The exact body also proves that the failure's message is not in it.
        await AssertResponseAsync(response, status, body);
    }

    [Fact]
    public async Task HealthEndpoints_IgnoreAuthorizationHeader()
    {
        var token = _services.GetRequiredService<IJwtTokenGenerator>()
            .GenerateToken("user-id", "user@example.test", [], tokenVersion: 0)
            .AccessToken;
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var live = await _client.GetAsync("/health/live");
        var ready = await _client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal(0, _identityLookups);

        // The same token does trigger the lookup on any other endpoint.
        await _client.GetAsync("/api/orders");
        Assert.Equal(1, _identityLookups);
    }

    private static async Task AssertResponseAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string body)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
    }

    private sealed class StubCheck : IHealthCheck
    {
        public bool Fails { get; set; }

        public int Calls { get; private set; }

        public Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context,
            CancellationToken cancellationToken = default)
        {
            Calls++;

            return Fails
                ? throw new InvalidOperationException(Secret)
                : Task.FromResult(HealthCheckResult.Healthy());
        }
    }
}
