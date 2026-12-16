using Banking.Gateway;
using Banking.Web.Errors;
using Banking.Web.Forwarding;
using Banking.Web.Health;
using Banking.Web.Logging;
using Banking.Web.Telemetry;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;

// The one address customers know (6.5). It forwards a request to the service that answers it and says where the request
// came from. Who the caller is and what they may do stays with the services: a gateway they trusted blindly would be one
// mistake away from opening the whole bank.
var builder = WebApplication.CreateBuilder(args);

const string ServiceName = "banking-gateway";
builder.Services.AddBankingLogging(ServiceName);
builder.AddBankingTelemetry(ServiceName);
builder.Services.AddSingleton<IHttpContextFactory, OwnTracesOnly>();

// The gateway's own errors (404, 502, 504) look like the bank's.
builder.Services.AddBankingProblemDetails();

// For a load balancer in front of the gateway, if there is one.
builder.Services.AddBankingForwardedHeaders(builder.Configuration);

// Read, and so checked, when the routes are made below, before the gateway listens.
builder.Services.AddOptions<UpstreamOptions>().BindConfiguration(UpstreamOptions.SectionName);
builder.Services.AddSingleton<IValidateOptions<UpstreamOptions>, UpstreamOptionsValidation>();

// YARP replaces X-Forwarded-For, -Proto and -Host with what it saw itself, so a caller cannot send its own.
builder.Services.AddReverseProxy();
builder.Services.AddSingleton<IProxyConfigProvider>(services => GatewayRoutes.From(services.GetRequiredService<IOptions<UpstreamOptions>>()));

// No dependency decides readiness: taking the gateway out because one service is down would close the others too.
builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseForwardedHeaders();
app.UseBankingRequestLogging();
app.UseExceptionHandler();
app.UseStatusCodePages();

if (!app.Environment.IsDevelopment())
{
    // Only here: the services behind the gateway have no door of their own to the internet. HSTS tells a browser that came
    // once over https never to try http again. Not for the health checks: an orchestrator asks over plain http from
    // inside, and would take a redirect for a failure. Not in development: there is no https there to send anybody to.
    app.UseWhen(
        context => !context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase),
        customers => customers.UseHsts().UseHttpsRedirection());
}

app.MapBankingHealthChecks();
app.MapReverseProxy();

app.Run();
