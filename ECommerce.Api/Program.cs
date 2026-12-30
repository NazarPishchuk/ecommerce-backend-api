using ECommerce.Api.Cors;
using ECommerce.Api.ErrorHandling;
using ECommerce.Api.HealthChecks;
using ECommerce.Api.RateLimiting;
using ECommerce.Application.Authentication;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Mapping;
using ECommerce.Application.Orders;
using ECommerce.Application.Services;
using ECommerce.Infrastructure.Authentication;
using ECommerce.Infrastructure.HealthChecks;
using ECommerce.Infrastructure.Identity;
using ECommerce.Infrastructure.Images;
using ECommerce.Infrastructure.Messaging;
using ECommerce.Infrastructure.Messaging.Payments;
using ECommerce.Infrastructure.Messaging.Refunds;
using ECommerce.Infrastructure.Orders;
using ECommerce.Infrastructure.Payments;
using ECommerce.Infrastructure.Persistence;
using ECommerce.Infrastructure.Persistence.Outbox;
using ECommerce.Infrastructure.Persistence.Repositories;
using ECommerce.Infrastructure.Persistence.Seeding;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Serilog;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, configuration) =>
{
    var seqServerUrl = context.Configuration["Seq:ServerUrl"]
        ?? throw new InvalidOperationException("Seq server URL is not configured.");

    var seqApiKey = context.Configuration["Seq:ApiKey"];

    configuration
        .ReadFrom.Configuration(context.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.Seq(seqServerUrl, apiKey: seqApiKey);
});

builder.Services
    .AddOptions<RabbitMqOptions>()
    .Bind(builder.Configuration.GetSection(RabbitMqOptions.SectionName))

    .Validate(
        options => !string.IsNullOrWhiteSpace(options.HostName),
        "RabbitMQ HostName is required.")

    .Validate(
        options => options.Port is > 0 and <= 65535,
        "RabbitMQ Port must be valid.")

    .Validate(
        options => !string.IsNullOrWhiteSpace(options.UserName),
        "RabbitMQ UserName is required.")

    .Validate(
        options => !string.IsNullOrWhiteSpace(options.Password),
        "RabbitMQ Password is required.")

    .Validate(
        options => !string.IsNullOrWhiteSpace(options.ExchangeName),
        "RabbitMQ ExchangeName is required.")

    .ValidateOnStart();

builder.Services.AddSingleton<RabbitMqPublisher>();

builder.Services.AddHostedService<OutboxProcessor>();

// Add services to the container.

builder.Services.AddControllers()
        .ConfigureApiBehaviorOptions(options =>
            // Image uploads reject another content type with an error code;
            // the inferred constraint would answer 415 without one.
            options.SuppressConsumesConstraintForFormFileParameters = true)
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.Converters
                .Add(new JsonStringEnumConverter());

            // Parser messages name internal .NET types; clients get the
            // field and a generic message instead.
            options.AllowInputFormatterExceptionMessages = false;
        });

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddApiCors(builder.Configuration);
builder.Services.AddApiRateLimiting(builder.Configuration);

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi


builder.Services.AddOpenApi(options =>
{
    // 1. Register JWT Bearer authentication in OpenAPI
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Components ??= new OpenApiComponents();

        document.Components.SecuritySchemes ??=
            new Dictionary<string, IOpenApiSecurityScheme>();

        document.Components.SecuritySchemes["Bearer"] =
            new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header
            };

        return Task.CompletedTask;
    });

    // 2. Apply JWT only to endpoints requiring authorization
    options.AddOperationTransformer((operation, context, cancellationToken) =>
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        var action = context.Description.ActionDescriptor as ControllerActionDescriptor;

        var requiresAuthorization = metadata.OfType<IAuthorizeData>().Any() ||
            action?.ControllerTypeInfo.GetCustomAttributes(inherit: true)
                .OfType<IAuthorizeData>().Any() == true ||
            action?.MethodInfo.GetCustomAttributes(inherit: true)
                .OfType<IAuthorizeData>().Any() == true;

        var allowsAnonymous = metadata.OfType<IAllowAnonymous>().Any() ||
            action?.ControllerTypeInfo.GetCustomAttributes(inherit: true)
                .OfType<IAllowAnonymous>().Any() == true ||
            action?.MethodInfo.GetCustomAttributes(inherit: true)
                .OfType<IAllowAnonymous>().Any() == true;

        operation.Security = [];

        if (!requiresAuthorization || allowsAnonymous || context.Document is null)
            return Task.CompletedTask;

        operation.Security.Add(new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("Bearer", context.Document)] = []
        });

        return Task.CompletedTask;
    });
});



builder.Services.AddDbContext<ECommerceDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("ECommerceDbConnectionString"))
           .UseSeeding((context, _) =>
           {
               IdentityDataSeeder.Seed(context);
           })
        .UseAsyncSeeding(
            async (context, _, cancellationToken) =>
            {
                await IdentityDataSeeder.SeedAsync(
                    context,
                    cancellationToken);
            }));



builder.Services.AddScoped<ICategoryRepository, CategoryRepository>();

builder.Services.AddScoped<ICartRepository, CartRepository>();

builder.Services.AddScoped<ICartService, CartService>();

builder.Services.AddScoped<IUnitOfWork>(sp =>
    sp.GetRequiredService<ECommerceDbContext>());

builder.Services.AddScoped<IIdentityService, IdentityService>();

builder.Services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();

builder.Services.AddScoped<IAuthService, AuthService>();

builder.Services.AddSingleton<IDemoMode, DemoMode>();

var authSessionOptions = builder.Configuration
    .GetSection(AuthSessionOptions.SectionName)
    .Get<AuthSessionOptions>()
    ?? new AuthSessionOptions();

if (authSessionOptions.Lifetime <= TimeSpan.Zero)
    throw new InvalidOperationException("Auth session lifetime must be positive.");

builder.Services.AddSingleton(authSessionOptions);

builder.Services.AddScoped<ISellerProfileService, SellerProfileService>();

builder.Services.AddScoped<IOutboxWriter, OutboxWriter>();

builder.Services.AddSingleton<IJwtTokenGenerator, JwtTokenGenerator>();

builder.Services.AddScoped<ICategoryService, CategoryService>();

builder.Services.AddScoped<IProductRepository, ProductRepository>();

builder.Services.AddScoped<IProductService, ProductService>();

builder.Services.AddScoped<IProductImageService, ProductImageService>();

builder.Services.AddSingleton<IImageProcessor, SkiaImageProcessor>();

var imageStorageOptions = builder.Configuration
    .GetSection(ProductImageStorageOptions.SectionName)
    .Get<ProductImageStorageOptions>()
    ?? new ProductImageStorageOptions();

if (string.IsNullOrWhiteSpace(imageStorageOptions.RootPath))
    throw new InvalidOperationException("Image storage root path is not configured.");

var uploadsPath = Path.GetFullPath(
    imageStorageOptions.RootPath,
    builder.Environment.ContentRootPath);

builder.Services.AddSingleton<IProductImageStorage>(sp =>
    new LocalProductImageStorage(
        uploadsPath,
        sp.GetRequiredService<ILogger<LocalProductImageStorage>>()));

builder.Services.AddScoped<ISellerProfileRepository, SellerProfileRepository>();

builder.Services.AddScoped<IOrderRepository, OrderRepository>();

builder.Services.AddScoped<IOrderService, OrderService>();

builder.Services.AddScoped<IAdminUserDataReader, AdminUserDataReader>();

builder.Services.AddScoped<IAdminUserRepository, AdminUserRepository>();

builder.Services.AddScoped<IAdminUserService, AdminUserService>();

builder.Services.AddScoped<IDashboardRepository, DashboardRepository>();

builder.Services.AddScoped<IDashboardService, DashboardService>();

builder.Services.AddSingleton(TimeProvider.System);

var orderReservationOptions = builder.Configuration
    .GetSection(OrderReservationOptions.SectionName)
    .Get<OrderReservationOptions>()
    ?? new OrderReservationOptions();

if (orderReservationOptions.Ttl <= TimeSpan.Zero)
    throw new InvalidOperationException("Order reservation TTL must be positive.");

if (orderReservationOptions.PaymentPendingGracePeriod < TimeSpan.Zero)
    throw new InvalidOperationException("Order payment pending grace period must not be negative.");

builder.Services.AddSingleton(orderReservationOptions);

var expiredOrderCancellationOptions = builder.Configuration
    .GetSection(ExpiredOrderCancellationOptions.SectionName)
    .Get<ExpiredOrderCancellationOptions>()
    ?? new ExpiredOrderCancellationOptions();

if (expiredOrderCancellationOptions.PollingInterval <= TimeSpan.Zero)
    throw new InvalidOperationException("Expired order polling interval must be positive.");

if (expiredOrderCancellationOptions.BatchSize is < 1 or > 1000)
    throw new InvalidOperationException("Expired order batch size must be between 1 and 1000.");

builder.Services.AddSingleton(expiredOrderCancellationOptions);

builder.Services.AddHostedService<ExpiredOrderCancellationWorker>();


builder.Services.Configure<JwtOptions>(
    builder.Configuration.GetSection(JwtOptions.SectionName));

var jwtOptions = builder.Configuration
    .GetSection(JwtOptions.SectionName)
    .Get<JwtOptions>()
    ?? throw new InvalidOperationException(
        "JWT configuration is missing.");

builder.Services
    .AddIdentity<ApplicationUser, IdentityRole>(options =>
    {
        options.SignIn.RequireConfirmedEmail = true;

        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan =
            TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<ECommerceDbContext>()
    .AddDefaultTokenProviders();


var paymentServiceInternalApiKey = builder.Configuration["PaymentService:InternalApiKey"];
if (string.IsNullOrWhiteSpace(paymentServiceInternalApiKey) ||
    paymentServiceInternalApiKey.Length < 32)
    throw new InvalidOperationException("PaymentService internal API key must be at least 32 characters.");

builder.Services.AddScoped<IOrderPaymentService, OrderPaymentService>();

// No automatic retries: an unknown result keeps the order in PaymentPending
// and the customer's next /pay repeats the same payment attempt.
builder.Services.AddHttpClient<
    IPaymentGateway,
    PaymentServiceClient>(client =>
    {
        client.BaseAddress = new Uri(
            builder.Configuration["PaymentService:BaseUrl"]
            ?? throw new InvalidOperationException(
                "PaymentService BaseUrl is not configured."));
        client.Timeout = builder.Configuration.GetValue(
            "PaymentService:Timeout",
            TimeSpan.FromSeconds(10));
        client.DefaultRequestHeaders.Add(
            "X-Internal-Api-Key",
            paymentServiceInternalApiKey);
    });

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme =
            JwtBearerDefaults.AuthenticationScheme;

        options.DefaultChallengeScheme =
            JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;

        options.TokenValidationParameters =
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwtOptions.Issuer,

                ValidateAudience = true,
                ValidAudience = jwtOptions.Audience,

                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(
                    Encoding.UTF8.GetBytes(jwtOptions.Key)),

                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,

                RoleClaimType = "role"
            };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var userId = context.Principal?
                    .FindFirst(JwtRegisteredClaimNames.Sub)?
                    .Value;

                var email = context.Principal?
                    .FindFirst(JwtRegisteredClaimNames.Email)?
                    .Value;

                var tokenVersionValue = context.Principal?
                    .FindFirst(CustomClaimTypes.TokenVersion)?
                    .Value;

                if(string.IsNullOrWhiteSpace(userId) ||
                    string.IsNullOrWhiteSpace(email) ||
                    !int.TryParse(
                        tokenVersionValue,
                        out var tokenVersion))
                {
                    context.Fail("Invalid token.");
                    return;
                }

                var demoMode = context.HttpContext
                    .RequestServices
                    .GetRequiredService<IDemoMode>();

                if (!demoMode.AllowsSessionOf(userId))
                {
                    context.Fail("Demo mode is disabled.");
                    return;
                }

                var identityService = context.HttpContext
                    .RequestServices
                    .GetRequiredService<IIdentityService>();

                var tokenVersionResult =
                    await identityService.GetTokenVersionAsync(userId);

                if (tokenVersionResult.IsFailure)
                {
                    context.Fail("Invalid token.");
                    return;
                }

                if (tokenVersionResult.Value != tokenVersion)
                {
                    context.Fail("Token has been revoked.");
                }
            }
        };
    });

builder.Services.AddAuthorization();


builder.Services.AddAutoMapper(
    cfg => { },
    typeof(CategoryMappingProfile));

if (builder.Environment.IsDevelopment())
{
    builder.Services
        .AddOptions<SeedAdminOptions>()
        .Bind(
            builder.Configuration.GetSection(
                SeedAdminOptions.SectionName))
        .Validate(
            options => !string.IsNullOrWhiteSpace(options.Email),
            "Seed admin email is required.")
        .Validate(
            options => !string.IsNullOrWhiteSpace(options.Password),
            "Seed admin password is required.")
        .ValidateOnStart();

    builder.Services.AddScoped<DevelopmentAdminSeeder>();
}

// Opt-in in every environment, Development included.
var demoDataEnabled = builder.Configuration.GetValue<bool>(
    $"{DemoDataOptions.SectionName}:{nameof(DemoDataOptions.Enabled)}");

if (demoDataEnabled)
{
    builder.Services
        .AddOptions<DemoDataOptions>()
        .Bind(
            builder.Configuration.GetSection(
                DemoDataOptions.SectionName))
        .Validate(
            options => !string.IsNullOrWhiteSpace(options.Password),
            "DemoData:Password is required when demo data is enabled.");

    builder.Services.AddScoped<DemoDataSeeder>();
    builder.Services.AddScoped<DemoCatalogSeeder>();
}

builder.Services.AddScoped<PaymentEventHandler>();
builder.Services.AddScoped<RefundEventHandler>();
builder.Services.AddHostedService<PaymentEventsConsumer>();

// The API still serves requests and keeps outgoing messages in the outbox
// without RabbitMQ, so losing the broker only degrades readiness.
builder.Services.AddSingleton<RabbitMqHealthCheck>();
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>(
        "database",
        HealthStatus.Unhealthy,
        tags: ["ready"],
        timeout: TimeSpan.FromSeconds(3))
    .AddCheck<RabbitMqHealthCheck>(
        "rabbitmq",
        HealthStatus.Degraded,
        tags: ["ready"],
        timeout: TimeSpan.FromSeconds(3));

var app = builder.Build();

if (app.Configuration.GetValue<bool>("Database:ApplyMigrationsOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    var database = scope.ServiceProvider.GetRequiredService<ECommerceDbContext>().Database;
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await database.MigrateAsync();
            break;
        }
        catch (SqlException exception) when (
            attempt < 12 && exception.Number is 1801 or 4060 or 53 or 233 or 40 or 2 or -2)
        {
            app.Logger.LogWarning(exception,
                "SQL Server is still starting. Retrying API migrations in 5 seconds.");
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint(
            "/openapi/v1.json",
            "ECommerce API v1");
    });
}

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();

    var adminSeeder =
        scope.ServiceProvider.GetRequiredService<DevelopmentAdminSeeder>();

    await adminSeeder.SeedAsync();
}

if (demoDataEnabled)
{
    await using var scope = app.Services.CreateAsyncScope();

    await scope.ServiceProvider
        .GetRequiredService<DemoDataSeeder>()
        .SeedAsync();

    await scope.ServiceProvider
        .GetRequiredService<DemoCatalogSeeder>()
        .SeedAsync();
}

// Request logging stays outside the exception handler: it records the final
// status code and does not log the exception a second time.
app.UseSerilogRequestLogging();

app.UseExceptionHandler();

app.UseStatusCodePages();

app.UseHttpsRedirection();

// Answers preflight requests itself, so they need no token and use no rate
// limiting permits. Runs first so that 401, 403 and 429 get CORS headers too.
app.UseCors(CorsExtensions.FrontendPolicy);

// Product images are public: files found in wwwroot are served here, before
// authentication and without using rate limiting permits.
app.UseStaticFiles();

// Missing in a fresh clone and in an empty volume; the file provider requires it.
Directory.CreateDirectory(uploadsPath);

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(uploadsPath),
    RequestPath = LocalProductImageStorage.PublicPath,

    // Every upload gets a new random name, so a URL never changes its content.
    OnPrepareResponse = context =>
        context.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable"
});

app.UseAuthentication();

// Needs the authenticated user; runs before authorization so that requests
// answered with 401 or 403 are counted too.
app.UseRateLimiter();

app.UseAuthorization();

app.MapControllers();

// Short-circuited: routing runs these endpoints directly, without the
// middleware above. Otherwise a request with a bearer token would query the
// database for its token version, even on the liveness endpoint.
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = HealthCheckResponseWriter.WriteStatusAsync
})
    .AllowAnonymous()
    .ShortCircuit();

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthCheckResponseWriter.WriteStatusWithChecksAsync
})
    .AllowAnonymous()
    .ShortCircuit();

app.Run();
