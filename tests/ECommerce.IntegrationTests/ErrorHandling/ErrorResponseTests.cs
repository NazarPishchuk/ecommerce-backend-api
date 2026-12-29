using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using ECommerce.Application.DTOs.Categories;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ECommerce.IntegrationTests.ErrorHandling;

/// <summary>
/// Error responses of the real Api pipeline. Failures come from a stub
/// category service behind GET /api/categories/{id}; no request here
/// reaches the database.
/// </summary>
public sealed class ErrorResponseTests : IDisposable
{
    private const string Secret = "Server=sql.internal;Password=planted-secret";
    private const string GenericDetail = "An unexpected error occurred. Please try again later.";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly StubCategoryService _categories = new();
    private readonly CapturedLogs _logs = new();
    private readonly ApiFactory _api = new("Server=unused.test");
    private readonly HttpClient _client;

    public ErrorResponseTests()
    {
        _client = _api
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ICategoryService>(_categories);

                // Serilog does not write to logger providers, so the whole
                // factory is replaced to observe what the Api logs.
                services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging =>
                    logging.SetMinimumLevel(LogLevel.Debug).AddProvider(_logs)));
            }))
            .CreateClient();
    }

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task UnexpectedException_ReturnsSafe500_AndIsLoggedOnce()
    {
        var exception = new InvalidOperationException(Secret);
        _categories.GetById = _ => throw exception;

        var response = await _client.GetAsync("/api/categories/1");

        var (problem, body) = await ReadProblemAsync(response, HttpStatusCode.InternalServerError);
        Assert.Equal(GenericDetail, problem.GetProperty("detail").GetString());
        Assert.DoesNotContain("planted-secret", body);
        Assert.DoesNotContain(nameof(InvalidOperationException), body);
        Assert.DoesNotContain(nameof(StubCategoryService), body);

        var error = Assert.Single(_logs.Errors);
        Assert.Same(exception, error.Exception);
    }

    [Theory]
    [InlineData(ErrorType.Validation, HttpStatusCode.BadRequest)]
    [InlineData(ErrorType.Unauthorized, HttpStatusCode.Unauthorized)]
    [InlineData(ErrorType.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(ErrorType.NotFound, HttpStatusCode.NotFound)]
    [InlineData(ErrorType.Conflict, HttpStatusCode.Conflict)]
    [InlineData(ErrorType.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task BusinessError_KeepsStatusCodeAndMessage(ErrorType type, HttpStatusCode status)
    {
        FailWith(new Error("Test.Code", type, "Safe message."));

        var response = await _client.GetAsync("/api/categories/1");

        var (problem, _) = await ReadProblemAsync(response, status);
        Assert.Equal("Test.Code", problem.GetProperty("code").GetString());
        Assert.Equal("Safe message.", problem.GetProperty("detail").GetString());
        Assert.Empty(_logs.Errors);
    }

    [Fact]
    public async Task BusinessFailure_HidesMessage_AndLogsOnlyTheCode()
    {
        const string message = "Email 'person@example.com' is already taken.";
        FailWith(new Error("Test.Failure", ErrorType.Failure, message));

        var response = await _client.GetAsync("/api/categories/1");

        var (problem, body) = await ReadProblemAsync(response, HttpStatusCode.InternalServerError);
        Assert.Equal("Test.Failure", problem.GetProperty("code").GetString());
        Assert.Equal(GenericDetail, problem.GetProperty("detail").GetString());
        Assert.DoesNotContain("person@example.com", body);

        var error = Assert.Single(_logs.Errors);
        Assert.Contains("Test.Failure", error.Message);
        Assert.DoesNotContain(_logs.Entries, entry => entry.Message.Contains("person@example.com"));
    }

    [Fact]
    public async Task UnknownRoute_Returns404Problem()
    {
        var response = await _client.GetAsync("/api/does-not-exist");

        await ReadProblemAsync(response, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ProtectedEndpointWithoutToken_Returns401Problem_WithChallenge()
    {
        var response = await _client.GetAsync("/api/orders");

        await ReadProblemAsync(response, HttpStatusCode.Unauthorized);
        Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
    }

    [Fact]
    public async Task MalformedJson_KeepsFieldErrors_WithoutInternalTypeNames()
    {
        using var content = new StringContent(
            """{ "email": 5, "password": "x" }""", Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/auth/login", content);

        var (problem, body) = await ReadProblemAsync(response, HttpStatusCode.BadRequest);
        var messages = problem.GetProperty("errors").GetProperty("$.email");
        Assert.NotEmpty(messages.EnumerateArray().ToList());
        Assert.DoesNotContain("System.", body);
        Assert.DoesNotContain("ECommerce.", body);
    }

    [Fact]
    public async Task ClientDisconnect_IsNotLoggedAsAnError()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _categories.GetById = async cancellationToken =>
        {
            started.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        };

        using var client = new CancellationTokenSource();
        var request = _client.GetAsync("/api/categories/1", client.Token);
        await started.Task.WaitAsync(Timeout);
        await client.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Timeout));

        // Logged by the exception handler middleware when it ends the request.
        await _logs.RequestAborted.WaitAsync(Timeout);
        Assert.Empty(_logs.Errors);
    }

    private void FailWith(Error error) =>
        _categories.GetById = _ => Task.FromResult(Result<GetCategoryDto>.Failure(error));

    /// <summary>Asserts what every error response has in common.</summary>
    private static async Task<(JsonElement Problem, string Body)> ReadProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var problem = json.RootElement.Clone();

        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("traceId").GetString()));

        return (problem, body);
    }

    private sealed class StubCategoryService : ICategoryService
    {
        public Func<CancellationToken, Task<Result<GetCategoryDto>>> GetById { get; set; } =
            _ => throw new NotSupportedException();

        public Task<Result<GetCategoryDto>> GetByIdAsync(int id, CancellationToken cancellationToken) =>
            GetById(cancellationToken);

        public Task<Result<IReadOnlyList<GetCategoryDto>>> GetAllAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<GetCategoryDto>> CreateAsync(CreateCategoryDto dto, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result> UpdateAsync(int id, UpdateCategoryDto dto, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result> DeleteAsync(int id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();
        private readonly TaskCompletionSource _requestAborted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<LogEntry> Entries => _entries.ToList();

        public IReadOnlyList<LogEntry> Errors =>
            _entries.Where(entry => entry.Level >= LogLevel.Error).ToList();

        public Task RequestAborted => _requestAborted.Task;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));

            if (eventId.Name == "RequestAborted")
                _requestAborted.TrySetResult();
        }

        public void Dispose()
        {
        }
    }
}
