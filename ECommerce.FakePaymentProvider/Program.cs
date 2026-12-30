using ECommerce.FakePaymentProvider.Configuration;
using ECommerce.FakePaymentProvider.Persistence;
using ECommerce.FakePaymentProvider.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services
    .AddOptions<FakeProviderOptions>()
    .Bind(builder.Configuration.GetSection(FakeProviderOptions.SectionName))
    .Validate(
        options => options.MerchantApiKey is { Length: >= FakeProviderOptions.MinimumMerchantApiKeyLength },
        "FakePaymentProvider:MerchantApiKey must be at least 32 characters.")
    .Validate(
        options => options.Refunds.DeclinedAmount is null or > 0m,
        "FakePaymentProvider:Refunds:DeclinedAmount must be positive when set.")
    .ValidateOnStart();

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

builder.Services.AddRazorPages();

builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddDbContext<FakePaymentProviderDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("FakePaymentProviderDbConnectionString")));

builder.Services.AddScoped<IPaymentSessionStore, PaymentSessionStore>();

builder.Services.AddScoped<IPaymentSessionService, PaymentSessionService>();

builder.Services.AddHttpClient<
    IPaymentWebhookSender,
    PaymentWebhookSender>();

var app = builder.Build();

if (app.Configuration.GetValue<bool>("Database:ApplyMigrationsOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    var database = scope.ServiceProvider.GetRequiredService<FakePaymentProviderDbContext>().Database;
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
                "SQL Server is still starting. Retrying fake payment provider migrations in 5 seconds.");
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

// The checkout page's assets live under wwwroot/pay/assets, so the page needs
// nothing outside /pay/*.
app.UseStaticFiles();

app.UseAuthorization();

app.MapControllers();

app.MapRazorPages();

app.Run();
