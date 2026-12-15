using ECommerce.FakePaymentProvider.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

builder.Services.AddRazorPages();

builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddSingleton<IPaymentSessionStore, PaymentSessionStore>();

builder.Services.AddScoped<IPaymentSessionService, PaymentSessionService>();

builder.Services.AddHttpClient<
    IPaymentWebhookSender,
    PaymentWebhookSender>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

app.MapRazorPages();

app.Run();
