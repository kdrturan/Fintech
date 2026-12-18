using System.Net;
using Banking.Web.Health;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Banking.IntegrationTests;

/// <summary>
/// Liveness and readiness (5.1), with the database or the broker taken away. Each test that takes something away runs
/// its own host, pointed at a port where nothing listens; the class's other tests keep the real ones.
/// </summary>
public sealed class HealthTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private const string NowhereDatabase = "Host=127.0.0.1;Port=1;Database=banking;Username=banking;Password=banking;Timeout=2";

    private const string NowhereBroker = "amqp://banking:banking@127.0.0.1:1/";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/health")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task With_the_database_and_the_broker_up_everything_is_healthy(string path)
    {
        var (status, body) = await GetAsync(api, path);

        status.ShouldBe(HttpStatusCode.OK);
        body.ShouldBe("Healthy");
    }

    [Fact]
    public async Task Without_the_broker_the_instance_still_takes_requests_but_says_it_is_degraded()
    {
        await using var noBroker = api.WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:RabbitMq", NowhereBroker));

        // Requests do not need the broker: their events wait in the outbox (ADR 0022). Taking every instance out of
        // rotation because the broker is down would stop the bank for nothing.
        var (status, body) = await GetAsync(noBroker, "/health/ready");
        status.ShouldBe(HttpStatusCode.OK);
        body.ShouldBe("Degraded");

        (await GetAsync(noBroker, "/health/live")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Without_Valkey_the_instance_still_takes_requests_but_says_it_is_degraded()
    {
        await using var noValkey = api.WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:Valkey", "127.0.0.1:1"));

        // Only sign-in needs the limits to be counted (it fails closed); the rest of the bank does not.
        var (status, body) = await GetAsync(noValkey, "/health/ready");
        status.ShouldBe(HttpStatusCode.OK);
        body.ShouldBe("Degraded");
    }

    [Fact]
    public async Task What_an_instance_cannot_reach_is_a_metric_by_name()
    {
        await using var noBroker = api.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:RabbitMq", NowhereBroker);
            builder.ConfigureTestServices(services => services.Configure<HealthCheckPublisherOptions>(options => options.Delay = TimeSpan.Zero));
        });
        using var healthy = Meters.Collect<int>(noBroker.Services, HealthMetrics.MeterName, HealthMetrics.Healthy);

        // Degraded, not unhealthy, and still 0: nobody reaches the broker.
        (await Meters.ObserveAsync(healthy, _ => true, Of("rabbitmq"))).ShouldBe(0);
        (await Meters.ObserveAsync(healthy, _ => true, Of("postgresql"))).ShouldBe(1);
        (await Meters.ObserveAsync(healthy, _ => true, Of("valkey"))).ShouldBe(1);

        static Func<IReadOnlyDictionary<string, object?>, bool> Of(string check) => tags => (string?)tags[HealthMetrics.CheckTag] == check;
    }

    [Fact]
    public async Task Without_the_database_the_instance_is_alive_but_not_ready()
    {
        await using var noDatabase = api.WithWebHostBuilder(builder => builder
            .UseSetting("ConnectionStrings:Banking", NowhereDatabase));

        // A teller is configured, and creating it needs the database: that waits, the application does not.
        var (status, body) = await GetAsync(noDatabase, "/health/ready");
        status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        body.ShouldBe("Unhealthy");

        // Restarting the process would not bring the database back: liveness does not look at it.
        (await GetAsync(noDatabase, "/health/live")).ShouldBe((HttpStatusCode.OK, "Healthy"));
    }

    [Fact]
    public async Task The_answer_tells_nothing_about_what_failed()
    {
        await using var noDatabase = api.WithWebHostBuilder(builder => builder.UseSetting("ConnectionStrings:Banking", NowhereDatabase));

        // The endpoint is public: no host names, ports or exception messages.
        var (_, body) = await GetAsync(noDatabase, "/health/ready");
        body.ShouldNotContain("127.0.0.1");
        body.ShouldNotContain("PostgreSQL", Case.Insensitive);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(WebApplicationFactory<Program> host, string path)
    {
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Cancellation);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancellation));
    }
}
