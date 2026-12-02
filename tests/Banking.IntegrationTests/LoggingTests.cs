using System.Net;
using System.Net.Http.Json;
using Banking.Web.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Context;
using Serilog.Events;

namespace Banking.IntegrationTests;

/// <summary>
/// The logging of the real API (5.2): one event per request with the user and the trace, the user on every event written
/// while the request is handled, personal data masked before any sink, and OTLP when an endpoint is configured.
/// </summary>
public sealed partial class LoggingTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_request_is_one_event_with_its_route_its_status_its_user_and_its_trace()
    {
        var logs = new CapturedLogs();
        await using var host = api.WithWebHostBuilder(logs.Install);
        using var client = host.CreateClient();

        using var response = await client.GetAsync("/accounts?note=not-for-the-log", Cancellation);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var request = await logs.RequestAsync("/accounts");
        request.Level.ShouldBe(LogEventLevel.Information);
        CapturedLogs.Value(request, "RequestMethod").ShouldBe("GET");
        CapturedLogs.Value(request, "StatusCode").ShouldBe(200);
        CapturedLogs.Value(request, BankingLogging.RouteProperty).ShouldBe("accounts");
        CapturedLogs.Value(request, BankingLogging.UserIdProperty).ShouldBe(api.CustomerId.ToString());
        request.TraceId.ShouldNotBeNull();

        // The query string can carry anything a client put there: it stays out.
        CapturedLogs.Everything(request).ShouldNotContain("not-for-the-log");
    }

    [Fact]
    public async Task The_query_string_stays_out_even_where_the_server_hands_over_the_raw_target()
    {
        // Kestrel gives the request line as it came (RawTarget), query included; the test server leaves it empty, so it
        // is set here by hand. Serilog would take the path from there if asked to include the query.
        var logs = new CapturedLogs();
        await using var host = api.WithWebHostBuilder(logs.Install);

        var context = await host.Server.SendAsync(
            request =>
            {
                request.Request.Method = HttpMethods.Get;
                request.Request.Path = "/accounts";
                request.Request.QueryString = new QueryString("?note=not-for-the-log");
                request.Features.Get<IHttpRequestFeature>()!.RawTarget = "/accounts?note=not-for-the-log";
            },
            Cancellation);
        context.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);

        var request = await logs.RequestAsync("/accounts");
        CapturedLogs.Everything(request).ShouldNotContain("not-for-the-log");
    }

    [Fact]
    public async Task A_request_without_a_token_has_no_user()
    {
        var logs = new CapturedLogs();
        await using var host = api.WithWebHostBuilder(logs.Install);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        using var response = await client.PostAsJsonAsync("/auth/login", new { email = BankingApiFactory.NewEmail(), password = "Wrong-Horse-1" }, Cancellation);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var request = await logs.RequestAsync("/auth/login");
        CapturedLogs.Value(request, "StatusCode").ShouldBe(401);
        request.Properties.ShouldNotContainKey(BankingLogging.UserIdProperty);
    }

    [Fact]
    public async Task Health_probes_are_not_logged_as_requests()
    {
        var logs = new CapturedLogs();
        await using var host = api.WithWebHostBuilder(logs.Install);
        using var client = host.CreateClient();

        foreach (var path in new[] { "/health", "/health/live", "/health/ready" })
        {
            (await client.GetAsync(path, Cancellation)).EnsureSuccessStatusCode().Dispose();
        }

        // A request after them, so the probes' events would be here by the time this one is.
        (await client.GetAsync("/accounts", Cancellation)).EnsureSuccessStatusCode().Dispose();
        await logs.RequestAsync("/accounts");

        logs.Requests("/health").ShouldBeEmpty();
        logs.Requests("/health/live").ShouldBeEmpty();
        logs.Requests("/health/ready").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_request_is_an_error_and_its_exception_carries_the_same_trace()
    {
        var logs = new CapturedLogs();
        var client = api.CreateBankingClient();
        var ahmet = await client.OpenAccountWithAsync(100m);
        var ayse = await client.OpenAccountAsync();

        await using var crashing = api.WithWebHostBuilder(builder =>
        {
            logs.Install(builder);
            builder.ConfigureTestServices(CrashingLedger.Install);
        });
        var crashingClient = new BankingClient(crashing.CreateClient(), client.Teller);

        using var response = await crashingClient.TransferAsync(ahmet.Id, ayse.Id, 30m);
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);

        var request = await logs.RequestAsync("/transfers");
        request.Level.ShouldBe(LogEventLevel.Error);
        CapturedLogs.Value(request, "StatusCode").ShouldBe(500);

        // The response says nothing about it; the log has the whole exception, and its trace id leads to the request.
        var failure = logs.Events.Where(logEvent => logEvent.Exception is InvalidOperationException).ShouldHaveSingleItem();
        failure.Exception!.Message.ShouldBe("Simulated crash after the Ledger posted.");
        failure.TraceId.ShouldBe(request.TraceId);
    }

    [Fact]
    public async Task Events_written_while_a_request_is_handled_carry_the_user()
    {
        var logs = new CapturedLogs();
        await using var host = api.WithWebHostBuilder(builder =>
        {
            logs.Install(builder);

            // Every SQL command the request runs, so that there are events from inside the request to look at.
            builder.UseSetting("Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore.Database.Command", "Information");
        });
        using var client = host.CreateClient();

        (await client.GetAsync("/accounts", Cancellation)).EnsureSuccessStatusCode().Dispose();
        var request = await logs.RequestAsync("/accounts");

        var commands = logs.Events
            .Where(logEvent => CapturedLogs.Text(logEvent, "SourceContext") == "Microsoft.EntityFrameworkCore.Database.Command")
            .Where(logEvent => logEvent.TraceId == request.TraceId)
            .ToList();
        commands.ShouldNotBeEmpty();
        commands.ShouldAllBe(command => CapturedLogs.Text(command, BankingLogging.UserIdProperty) == api.CustomerId.ToString());
    }

    [Fact]
    public async Task Personal_data_is_masked_before_any_sink_whoever_logs_it()
    {
        var logs = new CapturedLogs();
        await using var host = api.WithWebHostBuilder(logs.Install);
        var email = BankingApiFactory.NewEmail();
        var masked = string.Concat(email.AsSpan(0, 1), "***@example.com");

        // As some code in the application would: the address as a property, in the log context, and a password.
        var logger = host.Services.GetRequiredService<ILogger<LoggingTests>>();
        using (LogContext.PushProperty("Customer", email))
        {
            LogSignIn(logger, email, BankingApiFactory.Password);
        }

        var signIn = logs.Events.Where(logEvent => logEvent.MessageTemplate.Text.StartsWith("Sign-in attempt", StringComparison.Ordinal)).ShouldHaveSingleItem();
        CapturedLogs.Value(signIn, "Email").ShouldBe(masked);
        CapturedLogs.Value(signIn, "Customer").ShouldBe(masked);
        CapturedLogs.Value(signIn, "Password").ShouldBe(SensitiveDataMasking.Redacted);

        // And a real sign-up and a failed sign-in with the same address: it appears in no event at all.
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        (await client.PostAsJsonAsync("/auth/register", new { email, password = BankingApiFactory.Password }, Cancellation)).Dispose();
        (await client.PostAsJsonAsync("/auth/login", new { email, password = "Wrong-Horse-1" }, Cancellation)).Dispose();
        await logs.RequestAsync("/auth/login");

        logs.Events.ShouldNotBeEmpty();
        logs.Events.ShouldAllBe(logEvent => !CapturedLogs.Everything(logEvent).Contains(email, StringComparison.OrdinalIgnoreCase));
        logs.Events.ShouldAllBe(logEvent => !CapturedLogs.Everything(logEvent).Contains(BankingApiFactory.Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_an_otlp_endpoint_the_events_leave_over_otlp_already_masked()
    {
        await using var receiver = await OtlpReceiver.StartAsync();
        var email = BankingApiFactory.NewEmail();

        await using var host = api.WithWebHostBuilder(builder => builder
            .UseSetting(BankingLogging.OtlpEndpointKey, receiver.Endpoint)
            .UseSetting("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"));
        var logger = host.Services.GetRequiredService<ILogger<LoggingTests>>();
        LogSignIn(logger, email, BankingApiFactory.Password);

        // Events go out in batches, every few seconds.
        var everything = string.Empty;
        for (var attempt = 0; attempt < 100 && !everything.Contains("Sign-in attempt", StringComparison.Ordinal); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
            everything = string.Concat(receiver.Received.Where(request => request.Path == "/v1/logs").Select(request => request.Body));
        }

        everything.ShouldContain("Sign-in attempt");
        everything.ShouldContain(BankingLogging.ServiceName);
        everything.ShouldContain(BankingLogging.ServiceInstanceId);
        everything.ShouldContain(string.Concat(email.AsSpan(0, 1), "***@example.com"));
        everything.ShouldNotContain(email);
        everything.ShouldNotContain(BankingApiFactory.Password);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in attempt for {Email} with {Password}.")]
    private static partial void LogSignIn(ILogger logger, string email, string password);
}
