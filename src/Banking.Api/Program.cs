using Banking.Messaging;
using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Identity.Infrastructure;
using Banking.Modules.Identity.Presentation;
using Banking.Modules.Ledger.Infrastructure;
using Banking.Modules.Ledger.Presentation;
using Banking.Modules.Transfers.Infrastructure;
using Banking.Modules.Transfers.Presentation;
using Banking.Web.Authentication;
using Banking.Web.Cleanup;
using Banking.Web.Errors;
using Banking.Web.Forwarding;
using Banking.Web.Health;
using Banking.Web.Idempotency;
using Banking.Web.Logging;
using Banking.Web.RateLimiting;
using Banking.Web.Telemetry;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

// What this process is called in the logs, traces and metrics it sends.
const string ServiceName = "banking-api";

// Serilog under ILogger: personal data masked, JSON or readable console, OTLP when an endpoint is configured.
builder.Services.AddBankingLogging(ServiceName);

// Traces and metrics, OTLP to the same place. The messaging's spans carry a trace across the outbox and the broker.
builder.AddBankingTelemetry(ServiceName);

// One clock for the whole application; tests can replace it.
builder.Services.AddSingleton(TimeProvider.System);

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Unexpected exceptions become a 500 problem response without internal details.
builder.Services.AddBankingProblemDetails();

// Requests come through the gateway (6.5); only its word on where they came from counts.
builder.Services.AddBankingForwardedHeaders(builder.Configuration);

// Bearer tokens issued by the Identity module. Every endpoint requires one unless it is [AllowAnonymous].
builder.Services.AddJwtAuthentication(builder.Configuration);

// Each module brings its controllers from its own Presentation project.
builder.Services.AddControllers()
    .AddApplicationPart(typeof(AuthController).Assembly)
    .AddApplicationPart(typeof(AccountsController).Assembly)
    .AddApplicationPart(typeof(TransfersController).Assembly);

builder.Services.AddMediatR(options =>
{
    // The key comes from user-secrets or an environment variable (MediatR__LicenseKey), never from the repository.
    options.LicenseKey = builder.Configuration["MediatR:LicenseKey"];
    options.RegisterServicesFromAssemblies(
        IdentityModule.ApplicationAssembly,
        LedgerModule.ApplicationAssembly,
        TransfersModule.ApplicationAssembly);
});

var connectionString = builder.Configuration.GetConnectionString("Banking")
    ?? throw new InvalidOperationException("Connection string 'Banking' is not configured.");

// The broker connection and the outbox relay settings. Each module that publishes events registers its own relay.
builder.Services.AddMessaging(builder.Configuration);

// Liveness without dependencies, readiness with the database (and the broker, as degraded only).
builder.Services.AddBankingHealthChecks(connectionString);

// Limits per caller, counted in Valkey so every instance counts against the same limit (faz-5-kararlar §4, §5).
builder.Services.AddBankingRateLimiting(builder.Configuration);

// Stores Idempotency-Key requests for every module's [Idempotent] endpoints, in its own schema.
builder.Services.AddIdempotency(connectionString);
builder.Services.AddIdentityModule(connectionString, builder.Configuration);
builder.Services.AddLedgerModule(connectionString, builder.Configuration);
builder.Services.AddTransfersModule(connectionString, builder.Configuration);
builder.Services.AddAuditModule(connectionString, builder.Configuration);

// Rows past their retention, removed in batches by each module's own jobs (faz-5-kararlar §8).
builder.Services.AddBankingCleanup(builder.Configuration);

var app = builder.Build();

// Configure the HTTP request pipeline.
// Before everything: behind the gateway, the caller's address, scheme and host are in the headers it sends.
app.UseForwardedHeaders();

// First: one log event per request, timing everything after it.
app.UseBankingRequestLogging();
app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
}

// Not in development: the redirect from http to https makes clients drop the Authorization header, so a correct
// token would be answered with 401.
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Who is calling (the token), then whether they may (the endpoint's policy). The order matters.
app.UseAuthentication();
app.UseUserLogContext();

// After authentication, so the general limit counts per customer; before authorization, so a flood of requests that
// would be refused anyway is cut off first.
app.UseBankingRateLimiting();
app.UseAuthorization();

// Load balancers and orchestrators ask without a token: /health and /health/live, /health/ready.
app.MapBankingHealthChecks();

app.MapControllers();

app.Run();
