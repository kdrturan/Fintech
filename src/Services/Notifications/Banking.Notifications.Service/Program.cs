using Banking.Messaging;
using Banking.Modules.Notifications.Infrastructure;
using Banking.Modules.Notifications.Presentation;
using Banking.Web.Authentication;
using Banking.Web.Cleanup;
using Banking.Web.Configuration;
using Banking.Web.Errors;
using Banking.Web.Forwarding;
using Banking.Web.Health;
using Banking.Web.Logging;
using Banking.Web.RateLimiting;
using Banking.Web.Telemetry;

// The Notifications module in a process and a database of its own (6.4). It is fed by the same queue as when it ran in
// Banking.Api, and knows nothing the bank did not announce, except addresses, which it asks Identity for.
var builder = WebApplication.CreateBuilder(args);
builder.RefuseLocalCredentials();

const string ServiceName = "banking-notifications";
builder.Services.AddBankingLogging(ServiceName);
builder.AddBankingTelemetry(ServiceName);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddOpenApi();
builder.Services.AddBankingProblemDetails();
builder.Services.AddBankingForwardedHeaders(builder.Configuration);

// Users' tokens, checked with the keys Identity publishes (Jwt:JwksUrl). This service holds no signing key, so it can
// check a token and never make one.
builder.Services.AddJwtAuthentication(builder.Configuration);

builder.Services.AddControllers()
    .AddApplicationPart(typeof(NotificationsController).Assembly);

builder.Services.AddMediatR(options =>
{
    options.LicenseKey = builder.Configuration["MediatR:LicenseKey"];
    options.RegisterServicesFromAssembly(NotificationsModule.ApplicationAssembly);
});

// Its own database, not the bank's under another schema: neither can read the other's tables.
var connectionString = builder.Configuration.GetConnectionString("Notifications")
    ?? throw new InvalidOperationException("Connection string 'Notifications' is not configured.");

builder.Services.AddMessaging(builder.Configuration);
builder.Services.AddBankingHealthChecks(connectionString);

// The same Valkey and the same keys as the API: a customer's general limit is one limit, whichever service answers.
builder.Services.AddBankingRateLimiting(builder.Configuration);
builder.Services.AddNotificationsModule(connectionString, builder.Configuration);
builder.Services.AddBankingCleanup(builder.Configuration);

var app = builder.Build();

// The same pipeline as Banking.Api, in the same order; the reasons are written there.
app.UseForwardedHeaders();
app.UseBankingRequestLogging();
app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
}

app.UseAuthentication();
app.UseUserLogContext();
app.UseBankingRateLimiting();
app.UseAuthorization();

app.MapBankingHealthChecks();
app.MapControllers();

app.Run();
