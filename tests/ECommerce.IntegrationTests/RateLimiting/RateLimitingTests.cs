using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace ECommerce.IntegrationTests.RateLimiting;

/// <summary>
/// Rate limits of the real Api pipeline with real JWTs. Application services
/// are stubbed, so no request here reaches a database or a broker. Every
/// test has its own Api and thus its own counters; limits it does not set
/// come from appsettings.json.
/// </summary>
public sealed class RateLimitingTests : IDisposable
{
    private const string AnyEndpoint = "/api/auth/confirm-email?userId=1&token=t";
    private const string Login = "/api/auth/login";
    private const string Register = "/api/auth/register";
    private const string Resend = "/api/auth/resend-confirmation-email";
    private const string Checkout = "/api/orders";

    private const string Ip1 = "203.0.113.1";
    private const string Ip2 = "203.0.113.2";

    private readonly ApiFactory _api = new("Server=unused.test");

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task RequestOverTheLimit_Returns429Problem()
    {
        var client = new Client(CreateApi(("Global", 2)));

        Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync(AnyEndpoint));
        Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync(AnyEndpoint));

        // A forwarded address from the client itself does not reset the limit.
        var response = await client.SendAsync(HttpMethod.Get, AnyEndpoint, forwardedFor: Ip2);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.InRange(int.Parse(Assert.Single(response.Headers.GetValues("Retry-After"))), 1, 60);

        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var problem = json.RootElement;
        Assert.Equal(429, problem.GetProperty("status").GetInt32());
        Assert.Equal("Too Many Requests", problem.GetProperty("title").GetString());
        Assert.Equal("Too many requests. Please try again later.", problem.GetProperty("detail").GetString());
        Assert.Equal("RateLimit.Exceeded", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("traceId").GetString()));
        Assert.DoesNotContain(Ip1, body);
    }

    [Fact]
    public async Task GlobalLimit_IsSeparateForEachUserAndIp()
    {
        var client = new Client(CreateApi(("Global", 1)));

        Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync(AnyEndpoint, user: "a"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.GetStatusAsync(AnyEndpoint, user: "a"));

        // A user's limit follows the user to another address.
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.GetStatusAsync(AnyEndpoint, user: "a", ip: Ip2));

        Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync(AnyEndpoint, user: "b"));
        Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync(AnyEndpoint));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.GetStatusAsync(AnyEndpoint));
        Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync(AnyEndpoint, ip: Ip2));
    }

    [Fact]
    public async Task AuthPolicies_LimitEachEndpointPerIp_RegardlessOfUser()
    {
        var client = new Client(CreateApi(("Login", 1), ("Register", 2), ("ResendConfirmation", 1)));

        Assert.Equal(HttpStatusCode.OK, await client.PostStatusAsync(Login, user: "a"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.PostStatusAsync(Login, user: "b"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.PostStatusAsync(Login));
        Assert.Equal(HttpStatusCode.OK, await client.PostStatusAsync(Login, ip: Ip2));

        Assert.Equal(HttpStatusCode.Created, await client.PostStatusAsync(Register));
        Assert.Equal(HttpStatusCode.Created, await client.PostStatusAsync(Register));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.PostStatusAsync(Register));

        Assert.Equal(HttpStatusCode.Accepted, await client.PostStatusAsync(Resend));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.PostStatusAsync(Resend));

        // The stricter policies leave the global limit available.
        Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync(AnyEndpoint));
    }

    [Fact]
    public async Task OrderPolicies_LimitEachEndpointPerUser_AcrossOrders()
    {
        var client = new Client(CreateApi(("Checkout", 1), ("Payment", 2)));

        Assert.Equal(HttpStatusCode.OK, await client.PostStatusAsync("/api/orders/1/pay", user: "a"));
        Assert.Equal(HttpStatusCode.OK, await client.PostStatusAsync("/api/orders/2/pay", user: "a"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.PostStatusAsync("/api/orders/3/pay", user: "a"));
        Assert.Equal(HttpStatusCode.OK, await client.PostStatusAsync("/api/orders/3/pay", user: "b"));

        Assert.Equal(HttpStatusCode.Created, await client.PostStatusAsync(Checkout, user: "a"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.PostStatusAsync(Checkout, user: "a"));
    }

    [Fact]
    public async Task GlobalLimit_AlsoAppliesToEndpointsWithAPolicy()
    {
        var client = new Client(CreateApi(("Global", 1), ("Login", 5)));

        Assert.Equal(HttpStatusCode.OK, await client.PostStatusAsync(Login));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.PostStatusAsync(Login));
    }

    [Fact]
    public async Task HealthEndpoints_AreNotLimited()
    {
        var client = new Client(CreateApi(("Global", 1)));

        await client.GetStatusAsync(AnyEndpoint);
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.GetStatusAsync(AnyEndpoint));

        for (var request = 1; request <= 3; request++)
        {
            Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync("/health/live"));
            Assert.Equal(HttpStatusCode.OK, await client.GetStatusAsync("/health/ready"));
        }
    }

    [Fact]
    public void InvalidLimit_StopsStartup()
    {
        var api = CreateApi(("Payment", 0));

        Assert.Throws<OptionsValidationException>(() => api.CreateClient());
    }

    private WebApplicationFactory<ECommerce.Api.Controllers.ProductsController> CreateApi(
        params (string Name, int PerMinute)[] limits) =>
        _api.WithWebHostBuilder(builder =>
        {
            foreach (var (name, perMinute) in limits)
                builder.UseSetting($"RateLimiting:{name}PerMinute", perMinute.ToString());

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, TestClientAddress>();

                services.AddSingleton(ServiceStub.Create<IIdentityService>(
                    (nameof(IIdentityService.GetTokenVersionAsync), Task.FromResult(Result<int>.Success(0)))));

                services.AddSingleton(ServiceStub.Create<IAuthService>(
                    (nameof(IAuthService.LoginAsync),
                        Task.FromResult(Result<LoginResponse>.Success(new("token", DateTimeOffset.UnixEpoch)))),
                    (nameof(IAuthService.RegisterAsync),
                        Task.FromResult(Result<RegisterResponse>.Success(new("id")))),
                    (nameof(IAuthService.ResendEmailAsync), Task.FromResult(Result.Success())),
                    (nameof(IAuthService.ConfirmEmailAsync), Task.FromResult(Result.Success()))));

                services.AddSingleton(ServiceStub.Create<IOrderService>(
                    (nameof(IOrderService.CheckoutAsync),
                        Task.FromResult(Result<GetOrderDto>.Success(new GetOrderDto { Id = 1 })))));

                services.AddSingleton(ServiceStub.Create<IOrderPaymentService>(
                    (nameof(IOrderPaymentService.CreatePaymentAsync),
                        Task.FromResult(Result<CreateOrderPaymentResult>.Success(
                            new(Guid.Empty, "Pending", "http://pay.test"))))));

                services.PostConfigure<HealthCheckServiceOptions>(options =>
                {
                    options.Registrations.Single(check => check.Name == "database").Factory = _ => new HealthyCheck();
                    options.Registrations.Single(check => check.Name == "rabbitmq").Factory = _ => new HealthyCheck();
                });
            });
        });

    /// <summary>Sends requests from a chosen address, optionally as a signed-in customer.</summary>
    private sealed class Client(WebApplicationFactory<ECommerce.Api.Controllers.ProductsController> api)
    {
        private readonly HttpClient _http = api.CreateClient();
        private readonly IJwtTokenGenerator _tokens = api.Services.GetRequiredService<IJwtTokenGenerator>();

        public async Task<HttpStatusCode> GetStatusAsync(string url, string? user = null, string ip = Ip1) =>
            (await SendAsync(HttpMethod.Get, url, user, ip)).StatusCode;

        public async Task<HttpStatusCode> PostStatusAsync(string url, string? user = null, string ip = Ip1) =>
            (await SendAsync(HttpMethod.Post, url, user, ip)).StatusCode;

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string url,
            string? user = null,
            string ip = Ip1,
            string? forwardedFor = null)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Add(TestClientAddress.Header, ip);

            if (forwardedFor is not null)
                request.Headers.Add("X-Forwarded-For", forwardedFor);

            if (user is not null)
            {
                var token = _tokens.GenerateToken(user, $"{user}@example.test", [AppRoles.Customer], tokenVersion: 0);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            }

            // One body valid for every auth endpoint; the order endpoints ignore it.
            if (method == HttpMethod.Post)
            {
                request.Content = JsonContent.Create(new
                {
                    FirstName = "Test",
                    LastName = "User",
                    Email = "user@example.test",
                    Password = "password"
                });
            }

            return _http.SendAsync(request);
        }
    }

    /// <summary>TestServer has no client address; takes it from a test header.</summary>
    private sealed class TestClientAddress : IStartupFilter
    {
        public const string Header = "X-Test-Client-Ip";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[Header].ToString());
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class HealthyCheck : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(
            HealthCheckContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(HealthCheckResult.Healthy());
    }

    /// <summary>Answers the named methods with fixed results; any other call fails.</summary>
    public class ServiceStub : DispatchProxy
    {
        private Dictionary<string, object> _results = [];

        public static T Create<T>(params (string Method, object Result)[] results) where T : class
        {
            var service = Create<T, ServiceStub>();
            ((ServiceStub)(object)service)._results = results.ToDictionary(item => item.Method, item => item.Result);
            return service;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _results[method!.Name];
    }
}
