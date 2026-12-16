using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;

namespace Banking.IntegrationTests;

/// <summary>
/// The gateway (6.5): one address in front of both services, with real sockets between all three. What it lets through,
/// what it keeps inside, and what it says and does not say to the services about a request.
/// </summary>
public sealed class GatewayTests(GatewayFactory gateway) : IClassFixture<GatewayFactory>
{
    /// <summary>What the services answer but the gateway does not forward, on purpose.</summary>
    private static readonly string[] Inside = ["internal", ".well-known", "health", "openapi"];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_customer_reaches_both_services_at_one_address()
    {
        var email = BankingApiFactory.NewEmail();
        using var client = gateway.CreateClient();

        using var registered = await client.PostAsJsonAsync("/auth/register", new { email, password = BankingApiFactory.Password }, Cancellation);
        registered.StatusCode.ShouldBe(HttpStatusCode.Created);
        using var signedIn = await client.PostAsJsonAsync("/auth/login", new { email, password = BankingApiFactory.Password }, Cancellation);
        var token = (await signedIn.Content.ReadFromJsonAsync<LoginDto>(Cancellation))!.AccessToken;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var customer = new BankingClient(client, gateway.Bank.CreateTellerClient());
        var account = await customer.OpenAccountWithAsync(100m);
        (await customer.BalanceAsync(account.Id)).ShouldBe(100m);
        (await client.GetFromJsonAsync<MeDto>("/me", Cancellation))!.Email.ShouldBe(email);

        using var notifications = await client.GetAsync("/notifications?limit=5", Cancellation);
        notifications.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await notifications.Content.ReadAsStringAsync(Cancellation)).ShouldContain("items");
    }

    [Fact]
    public async Task The_services_still_check_every_token_themselves()
    {
        using var client = gateway.CreateClient();

        foreach (var path in new[] { "/accounts", "/notifications" })
        {
            using var anonymous = await client.GetAsync(path, Cancellation);
            anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

            // The service's own answer, passed on as it is: the client still learns why, and how to sign in.
            (await BankingClient.ErrorCodeAsync(anonymous)).ShouldBe("auth.unauthenticated");
            anonymous.Headers.WwwAuthenticate.ToString().ShouldStartWith("Bearer");
        }
    }

    [Fact]
    public void Every_endpoint_is_either_public_here_or_inside_on_purpose()
    {
        var routes = gateway.Services.GetRequiredService<IProxyConfigProvider>().GetConfig().Routes;

        ShouldBeForwardedTo("bank", gateway.Bank.Services);
        ShouldBeForwardedTo("notifications", gateway.Notifications.Services);

        // A new controller fails here until somebody decides whether customers may reach it.
        void ShouldBeForwardedTo(string upstream, IServiceProvider services)
        {
            var segments = services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
                .Select(endpoint => endpoint.RoutePattern.RawText!.TrimStart('/').Split('/')[0])
                .Distinct()
                .Except(Inside);

            segments.ShouldBe(routes.Where(route => route.ClusterId == upstream).Select(route => route.RouteId), ignoreOrder: true);
        }
    }

    /// <summary>
    /// Sent as raw bytes: HttpClient would tidy the path up before sending it. Each carries the service's real
    /// credentials, so a request that got through would be answered 200, with a token. 404 is the gateway's: no such
    /// route. 401 is the bank's: to it these are unknown paths under <c>/auth</c>, as a slash that arrives encoded stays
    /// part of a name.
    /// </summary>
    [Theory]
    [InlineData("/internal/oauth/token", 404)]
    [InlineData("/INTERNAL/oauth/token", 404)]
    [InlineData("//internal/oauth/token", 404)]
    [InlineData("/%69nternal/oauth/token", 404)]
    [InlineData("/auth/../internal/oauth/token", 404)]
    [InlineData("/auth/%2e%2e/internal/oauth/token", 404)]
    [InlineData("/auth/..%2finternal/oauth/token", 401)]
    [InlineData("/auth/..%5cinternal/oauth/token", 401)]
    [InlineData("/auth/..;/internal/oauth/token", 401)]
    [InlineData("http://localhost/internal/oauth/token", 404)]
    public async Task No_spelling_of_an_internal_path_gets_through(string target, int answer)
    {
        (await PostForTokenAsync(gateway.Bank.Address, "/internal/oauth/token")).ShouldBe(200);

        (await PostForTokenAsync(gateway.ClientOptions.BaseAddress, target)).ShouldBe(answer);
    }

    [Theory]
    [InlineData("/health/ready")]
    [InlineData("/health")]
    public async Task Its_health_is_its_own(string path)
    {
        // Both services out of reach: the gateway still says it can take requests.
        await using var lonely = Started(gateway.WithWebHostBuilder(host => host.UseSetting("Upstreams:Bank", Unused()).UseSetting("Upstreams:Notifications", Unused())));
        using var client = lonely.CreateClient();

        (await client.GetAsync(path, Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Links_name_the_address_the_customer_used()
    {
        using var client = gateway.CreateClientOf(gateway.Bank.CreateBankingClient());

        using var opened = await BankingClient.PostAsync(client, "/accounts", new { currency = "TRY" }, BankingClient.NewKey());

        opened.StatusCode.ShouldBe(HttpStatusCode.Created);
        var location = opened.Headers.Location.ShouldNotBeNull();
        location.GetLeftPart(UriPartial.Authority).ShouldBe(gateway.ClientOptions.BaseAddress.GetLeftPart(UriPartial.Authority));
        (await client.GetAsync(location, Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Behind_a_load_balancer_that_ends_tls_browsers_are_told_to_stay_on_https()
    {
        await using var host = gateway.WithWebHostBuilder(builder =>
        {
            ClientAddresses.Install(builder);
            builder.UseEnvironment(Environments.Production);
            builder.UseSetting("Upstreams:AllowHttp", "true");
            builder.UseSetting("TrustedProxies:Addresses:0", "10.1.2.3");
            builder.UseSetting("HTTPS_PORT", "443");
        });
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://bank.example"), AllowAutoRedirect = false });

        using var secure = await AskAsync("https", "/nothing");
        secure.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        secure.Headers.GetValues("Strict-Transport-Security").ShouldHaveSingleItem();

        using var plain = await AskAsync("http", "/nothing");
        plain.StatusCode.ShouldBe(HttpStatusCode.TemporaryRedirect);
        plain.Headers.Location.ShouldBe(new Uri("https://bank.example/nothing"));

        // An orchestrator asks over plain http, and a redirect would count as a failure.
        using var probe = await AskAsync("http", "/health/live");
        probe.StatusCode.ShouldBe(HttpStatusCode.OK);

        async Task<HttpResponseMessage> AskAsync(string scheme, string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add(ClientAddresses.Header, "10.1.2.3");
            request.Headers.Add("X-Forwarded-Proto", scheme);
            return await client.SendAsync(request, Cancellation);
        }
    }

    [Fact]
    public async Task Each_customers_address_is_counted_by_itself_and_none_can_choose_another()
    {
        await using var bank = Started(gateway.Bank.WithWebHostBuilder(host => Limited(host)));
        await using var front = Started(gateway.WithWebHostBuilder(host =>
        {
            host.UseSetting("Upstreams:Bank", bank.ClientOptions.BaseAddress.ToString());
            ClientAddresses.Install(host);
        }));
        using var client = front.CreateClient();

        // The same caller, claiming another address each time.
        (await SignInAsync(client, from: "203.0.113.1", claiming: "198.51.100.1")).ShouldBe(HttpStatusCode.Unauthorized);
        (await SignInAsync(client, from: "203.0.113.1", claiming: "198.51.100.2")).ShouldBe(HttpStatusCode.Unauthorized);
        (await SignInAsync(client, from: "203.0.113.1", claiming: "198.51.100.3")).ShouldBe(HttpStatusCode.TooManyRequests);

        // Another customer comes through the same gateway and has the whole limit.
        (await SignInAsync(client, from: "203.0.113.2")).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_notifications_service_counts_the_customers_address_too()
    {
        await using var service = Started(gateway.Notifications.WithWebHostBuilder(host =>
        {
            Limited(host);
            host.UseSetting("RateLimits:Policies:general:PermitLimit", "2");
        }));
        await using var front = Started(gateway.WithWebHostBuilder(host =>
        {
            host.UseSetting("Upstreams:Notifications", service.ClientOptions.BaseAddress.ToString());
            ClientAddresses.Install(host);
        }));
        using var client = front.CreateClient();

        (await AskAsync("203.0.113.1")).ShouldBe(HttpStatusCode.Unauthorized);
        (await AskAsync("203.0.113.1")).ShouldBe(HttpStatusCode.Unauthorized);
        (await AskAsync("203.0.113.1")).ShouldBe(HttpStatusCode.TooManyRequests);
        (await AskAsync("203.0.113.2")).ShouldBe(HttpStatusCode.Unauthorized);

        async Task<HttpStatusCode> AskAsync(string from)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/notifications");
            request.Headers.Add(ClientAddresses.Header, from);
            using var response = await client.SendAsync(request, Cancellation);
            return response.StatusCode;
        }
    }

    [Theory]
    [InlineData("10.1.2.3", true)] // The gateway's address, as configured...
    [InlineData("10.1.2.4", false)] // ...its neighbour...
    [InlineData("172.20.5.6", true)] // ...and a whole network.
    [InlineData("127.0.0.1", false)] // Trusted by ASP.NET Core's defaults, not by ours.
    public async Task A_service_believes_forwarded_addresses_from_its_trusted_proxies_only(string sender, bool believed)
    {
        // In Production, where no appsettings file trusts the developer's own machine.
        await using var bank = gateway.Bank.WithWebHostBuilder(host =>
        {
            Limited(host);
            ClientAddresses.Install(host);
            host.UseEnvironment(Environments.Production);
            host.UseSetting("TrustedProxies:Addresses:0", "10.1.2.3");
            host.UseSetting("TrustedProxies:Networks:0", "172.20.0.0/16");
        });
        using var client = InMemory(bank);

        // Believed, these are three customers; otherwise one caller who tried three times.
        await SignInAsync(client, sender, claiming: "198.51.100.1");
        await SignInAsync(client, sender, claiming: "198.51.100.2");
        (await SignInAsync(client, sender, claiming: "198.51.100.3")).ShouldBe(believed ? HttpStatusCode.Unauthorized : HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Without_a_trusted_proxy_forwarded_addresses_are_ignored()
    {
        await using var bank = gateway.Bank.WithWebHostBuilder(host =>
        {
            Limited(host);
            ClientAddresses.Install(host);
            host.UseEnvironment(Environments.Production);
        });
        using var client = InMemory(bank);

        await SignInAsync(client, "10.1.2.3", claiming: "198.51.100.1");
        await SignInAsync(client, "10.1.2.3", claiming: "198.51.100.2");
        (await SignInAsync(client, "10.1.2.3", claiming: "198.51.100.3")).ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_request_starts_a_trace_of_the_banks_own(bool sampled)
    {
        var spans = new CapturedSpans();
        await using var host = Started(gateway.WithWebHostBuilder(spans.Install));
        using var client = host.CreateClient();
        var (outside, _, header) = CapturedSpans.NewTrace(sampled);
        var path = $"/accounts/{Guid.CreateVersion7()}";

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("traceparent", header);
        request.Headers.Add("tracestate", "vendor=outside");
        request.Headers.Add("baggage", "userId=outside");
        (await client.SendAsync(request, Cancellation)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // Recorded even if the caller asked not to be, and starting at the gateway.
        var entered = await SpanAsync(span => span.Kind == ActivityKind.Server && span.ParentSpanId == default && Path(span) == path);
        entered.TraceId.ShouldNotBe(outside);
        entered.TraceStateString.ShouldBeNullOrEmpty();
        entered.Baggage.ShouldBeEmpty();

        // Gateway, its call, the API: one trace without a hole.
        var forwarded = await spans.SingleAsync(entered.TraceId, span => span.Kind == ActivityKind.Client && span.ParentSpanId == entered.SpanId);
        (await spans.SingleAsync(entered.TraceId, span => span.Kind == ActivityKind.Server && span.ParentSpanId == forwarded.SpanId)).Baggage.ShouldBeEmpty();
        spans.Of(outside).Where(span => span.Source.Name != "System.Net.Http").ShouldBeEmpty();

        async Task<Activity> SpanAsync(Func<Activity, bool> which)
        {
            for (var attempt = 0; attempt < 50; attempt++)
            {
                if (spans.Spans.SingleOrDefault(which) is { } found)
                {
                    return found;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), Cancellation);
            }

            throw new ShouldAssertException($"No span for {path} starts a trace.");
        }

        static string? Path(Activity span) => span.GetTagItem("url.path") as string;
    }

    [Fact]
    public async Task While_one_service_is_down_the_other_still_answers()
    {
        await using var host = Started(gateway.WithWebHostBuilder(builder => builder.UseSetting("Upstreams:Notifications", Unused())));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = gateway.Bank.CreateBankingClient().Http.DefaultRequestHeaders.Authorization;

        using var down = await client.GetAsync("/notifications", Cancellation);
        down.StatusCode.ShouldBe(HttpStatusCode.BadGateway);

        // In the bank's own error format, and without saying who did not answer.
        var problem = await BankingClient.ProblemAsync(down);
        problem.GetProperty("status").GetInt32().ShouldBe(502);
        problem.ToString().ShouldNotContain("127.0.0.1");

        (await client.GetAsync("/accounts", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_service_that_does_not_answer_is_asked_once_and_given_up_on()
    {
        var asked = 0;
        await using var bank = Started(gateway.Bank.WithWebHostBuilder(host => host.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(new Silent(() => Interlocked.Increment(ref asked))))));
        await using var host = Started(gateway.WithWebHostBuilder(builder => builder
            .UseSetting("Upstreams:Bank", bank.ClientOptions.BaseAddress.ToString())
            .UseSetting("Upstreams:Timeout", "00:00:01")));
        using var client = host.CreateClient();

        // Far more than the gateway's second, far less than its default: a gateway that ignored the setting fails here.
        client.Timeout = TimeSpan.FromSeconds(15);

        using var response = await BankingClient.PostAsync(client, "/transfers", new { amount = 1m }, BankingClient.NewKey());

        // Not sent a second time: nobody knows whether the first one moved the money. The customer can ask again with
        // the same key.
        response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        asked.ShouldBe(1);
    }

    [Theory]
    [InlineData("Upstreams:Bank", "")]
    [InlineData("Upstreams:Notifications", "localhost")]
    [InlineData("Upstreams:Bank", "ftp://bank/")]
    [InlineData("Upstreams:AllowHttp", "false")]
    [InlineData("Upstreams:Timeout", "00:00:00")]
    [InlineData("TrustedProxies:Addresses:0", "gateway")]
    [InlineData("TrustedProxies:Networks:0", "10.0.0.0/99")]
    public void Wrong_settings_stop_it_from_starting(string key, string value)
    {
        using var host = gateway.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        var failure = Should.Throw<Exception>(() => Started(host));

        (failure is OptionsValidationException or InvalidOperationException).ShouldBeTrue(failure.ToString());
        failure.Message.ShouldContain(key.Split(':')[1]);
    }

    private static WebApplicationFactory<T> Started<T>(WebApplicationFactory<T> host)
        where T : class
    {
        host.UseKestrel(0);
        host.StartServer();
        return host;
    }

    /// <summary>Two sign-ins an address, counted from zero.</summary>
    private static void Limited(IWebHostBuilder host) => host
        .UseSetting("RateLimits:Enabled", "true")
        .UseSetting("RateLimits:KeyPrefix", $"test.{Guid.NewGuid():N}")
        .UseSetting("RateLimits:Policies:login:PermitLimit", "2");

    private static HttpClient InMemory(WebApplicationFactory<Program> bank) =>
        bank.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>A sign-in of somebody unknown: 401, unless the limit comes first.</summary>
    private static async Task<HttpStatusCode> SignInAsync(HttpClient client, string from, string? claiming = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = JsonContent.Create(new { email = BankingApiFactory.NewEmail(), password = BankingApiFactory.Password }),
        };
        request.Headers.Add(ClientAddresses.Header, from);
        if (claiming is not null)
        {
            request.Headers.Add("X-Forwarded-For", claiming);
        }

        using var response = await client.SendAsync(request, Cancellation);
        return response.StatusCode;
    }

    /// <summary>An address nobody listens on.</summary>
    private static string Unused()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
    }

    private static async Task<int> PostForTokenAsync(Uri address, string target)
    {
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{BankingApiFactory.ServiceClientId}:{Uri.EscapeDataString(BankingApiFactory.ServiceSecret)}"));
        const string Body = "grant_type=client_credentials";
        var request = string.Join(
            "\r\n",
            $"POST {target} HTTP/1.1",
            "Host: localhost",
            $"Authorization: Basic {credentials}",
            "Content-Type: application/x-www-form-urlencoded",
            $"Content-Length: {Body.Length}",
            "Connection: close",
            string.Empty,
            Body);

        using var connection = new TcpClient();
        await connection.ConnectAsync(address.Host, address.Port, Cancellation);
        await using var stream = connection.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), Cancellation);
        using var reader = new StreamReader(stream);
        var status = await reader.ReadLineAsync(Cancellation);
        return int.Parse(status!.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Takes a request and says nothing until the caller gives up.</summary>
    private sealed class Silent(Action asked) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app => app.Run(async context =>
        {
            asked();
            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        });
    }
}
