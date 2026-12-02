using System.Net;
using System.Net.Http.Json;
using Banking.Web.Errors;
using Banking.Web.RateLimiting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using StackExchange.Redis;

namespace Banking.IntegrationTests;

/// <summary>
/// Rate limits (5.5), counted in a real Valkey. Each test gets a host with limits on, often lowered so a handful of
/// requests reaches them, and a key prefix of its own, so its counts start at zero. Addresses are chosen per request
/// (<see cref="ClientAddresses"/>).
/// </summary>
public sealed class RateLimitingTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private const string WrongPassword = "Wrong-Horse-1";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_in_attempts_from_one_address_are_limited_and_other_addresses_are_not()
    {
        await using var host = Limited(("RateLimits:Policies:login:PermitLimit", "3"));
        using var rejected = Meters.Collect<long>(host.Services, RateLimitMetrics.MeterName, RateLimitMetrics.RejectedName);

        // A different e-mail address each time: only the limit per address can stop these.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            (await SignInAsync(host, "10.0.0.1", BankingApiFactory.NewEmail(), WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using var limited = await SignInAsync(host, "10.0.0.1", BankingApiFactory.NewEmail(), WrongPassword);
        await ShouldBeLimitedAsync(limited);
        (await SignInAsync(host, "10.0.0.2", BankingApiFactory.NewEmail(), WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var measurement = rejected.GetMeasurementSnapshot().ShouldHaveSingleItem();
        measurement.Tags[RateLimitMetrics.PolicyTag].ShouldBe(RateLimitPolicies.Login);
        measurement.Tags[RateLimitMetrics.ReasonTag].ShouldBe(RateLimitMetrics.LimitExceeded);
    }

    [Fact]
    public async Task One_address_guessing_cannot_lock_a_customer_out()
    {
        await using var host = Limited();
        var email = BankingApiFactory.NewEmail();
        await api.RegisterAndSignInAsync(email);

        // Four wrong guesses get their 401; the fifth, which would lock the account, never reaches the password.
        for (var guess = 0; guess < 4; guess++)
        {
            (await SignInAsync(host, "10.0.0.66", email, WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await ShouldBeLimitedAsync(await SignInAsync(host, "10.0.0.66", email, WrongPassword));
        await ShouldBeLimitedAsync(await SignInAsync(host, "10.0.0.66", email, BankingApiFactory.Password));

        // The customer, somewhere else, signs in as if nothing had happened.
        (await SignInAsync(host, "10.0.0.77", email, BankingApiFactory.Password)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_successful_sign_in_clears_what_its_address_had_counted()
    {
        await using var host = Limited();
        var email = BankingApiFactory.NewEmail();
        await api.RegisterAndSignInAsync(email);

        for (var typo = 0; typo < 3; typo++)
        {
            (await SignInAsync(host, "10.0.1.1", email, WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await SignInAsync(host, "10.0.1.1", email, BankingApiFactory.Password)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Counting starts again: four more before the limit, not one.
        for (var typo = 0; typo < 4; typo++)
        {
            (await SignInAsync(host, "10.0.1.1", email, WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        await ShouldBeLimitedAsync(await SignInAsync(host, "10.0.1.1", email, WrongPassword));
    }

    [Fact]
    public async Task The_sign_in_window_moves_on_one_attempt_at_a_time()
    {
        // Two attempts in two seconds. The second one, a second after the first, keeps the key alive: whatever is
        // allowed again later is allowed because the first attempt left the window, not because the key expired.
        await using var host = Limited(("RateLimits:Policies:login:PermitLimit", "2"), ("RateLimits:Policies:login:Window", "00:00:02"));

        (await SignInAsync(host, "10.0.2.1", BankingApiFactory.NewEmail(), WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        (await SignInAsync(host, "10.0.2.1", BankingApiFactory.NewEmail(), WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var limited = await SignInAsync(host, "10.0.2.1", BankingApiFactory.NewEmail(), WrongPassword);
        await ShouldBeLimitedAsync(limited);

        // About a second until the first attempt leaves: then one more, and only one.
        await Task.Delay(TimeSpan.FromMilliseconds(1100), Cancellation);
        (await SignInAsync(host, "10.0.2.1", BankingApiFactory.NewEmail(), WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await ShouldBeLimitedAsync(await SignInAsync(host, "10.0.2.1", BankingApiFactory.NewEmail(), WrongPassword));
    }

    [Fact]
    public async Task Money_movements_are_limited_per_customer()
    {
        await using var host = Limited(("RateLimits:Policies:money:PermitLimit", "2"));
        using var ahmetHttp = host.CreateClient();
        var ahmet = new BankingClient(ahmetHttp, ahmetHttp);
        var source = await ahmet.OpenAccountAsync();
        var destination = await ahmet.OpenAccountAsync();

        // Refused by the Ledger (no money), but each one still a money movement asked for.
        for (var transfer = 0; transfer < 2; transfer++)
        {
            using var refused = await ahmet.TransferAsync(source.Id, destination.Id, 1m);
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }

        await ShouldBeLimitedAsync(await ahmet.TransferAsync(source.Id, destination.Id, 1m));

        // Another customer has a budget of their own.
        var (_, token) = await api.RegisterAndSignInAsync(BankingApiFactory.NewEmail());
        using var ayseHttp = host.CreateClient();
        ayseHttp.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var ayse = new BankingClient(ayseHttp, ayseHttp);
        var hers = await ayse.OpenAccountAsync();
        using var allowed = await ayse.TransferAsync(hers.Id, destination.Id, 1m);
        allowed.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Every_endpoint_has_a_general_limit_but_health_probes_do_not()
    {
        await using var host = Limited(("RateLimits:Policies:general:PermitLimit", "3"));
        using var http = host.CreateClient();

        for (var request = 0; request < 3; request++)
        {
            (await http.GetAsync("/accounts", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await ShouldBeLimitedAsync(await http.GetAsync("/accounts", Cancellation));

        for (var probe = 0; probe < 6; probe++)
        {
            (await http.GetAsync("/health/live", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_general_bucket_refills_as_time_passes()
    {
        // Two tokens, refilled at two a second: one every half second.
        await using var host = Limited(("RateLimits:Policies:general:PermitLimit", "2"), ("RateLimits:Policies:general:Window", "00:00:01"));
        using var http = host.CreateClient();

        (await http.GetAsync("/accounts", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await http.GetAsync("/accounts", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldBeLimitedAsync(await http.GetAsync("/accounts", Cancellation));

        await Task.Delay(TimeSpan.FromMilliseconds(600), Cancellation);
        (await http.GetAsync("/accounts", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Without_Valkey_sign_in_is_refused_and_the_rest_of_the_bank_goes_on()
    {
        await using var host = Limited(("ConnectionStrings:Valkey", "127.0.0.1:1"));
        using var rejected = Meters.Collect<long>(host.Services, RateLimitMetrics.MeterName, RateLimitMetrics.RejectedName);
        using var unchecked_ = Meters.Collect<long>(host.Services, RateLimitMetrics.MeterName, RateLimitMetrics.UncheckedName);

        // Fail closed: no guessing at passwords while the limits cannot be counted.
        using var signIn = await SignInAsync(host, "10.0.3.1", BankingApiFactory.NewEmail(), WrongPassword);
        signIn.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await ProblemAsync(signIn)).Extensions[ErrorResponses.ErrorCodeKey]!.ToString().ShouldBe(RateLimiting.UnavailableErrorCode);
        rejected.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags[RateLimitMetrics.ReasonTag].ShouldBe(RateLimitMetrics.StoreUnavailable);

        // Fail open: customers keep their bank, unlimited for a while, and the metric says so.
        using var http = host.CreateClient();
        (await http.GetAsync("/accounts", Cancellation)).StatusCode.ShouldBe(HttpStatusCode.OK);
        unchecked_.GetMeasurementSnapshot().ShouldContain(measurement => (string?)measurement.Tags[RateLimitMetrics.PolicyTag] == RateLimitPolicies.General);
    }

    [Fact]
    public async Task Valkey_keeps_neither_the_address_nor_the_e_mail_and_forgets_on_its_own()
    {
        var prefix = $"test.{Guid.NewGuid():N}";
        await using var host = Limited(("RateLimits:KeyPrefix", prefix));
        var email = BankingApiFactory.NewEmail();

        (await SignInAsync(host, "10.9.8.7", email, WrongPassword)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        await using var valkey = await ConnectionMultiplexer.ConnectAsync(api.ValkeyConnectionString);
        var server = valkey.GetServers().Single();
        var keys = new List<RedisKey>();
        await foreach (var key in server.KeysAsync(pattern: $"{prefix}:*"))
        {
            keys.Add(key);
        }

        // login, login-target and general: one key each.
        keys.Count.ShouldBe(3);
        foreach (var key in keys)
        {
            var name = key.ToString();
            name.ShouldNotContain("10.9.8.7");
            name.ShouldNotContain(email, Case.Insensitive);
            (await valkey.GetDatabase().KeyTimeToLiveAsync(key)).ShouldNotBeNull().ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(15));
        }
    }

    private WebApplicationFactory<Program> Limited(params (string Key, string Value)[] settings) =>
        api.WithWebHostBuilder(builder =>
        {
            ClientAddresses.Install(builder);
            builder.UseSetting("RateLimits:Enabled", "true");
            builder.UseSetting("RateLimits:KeyPrefix", $"test.{Guid.NewGuid():N}");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });

    private static async Task<HttpResponseMessage> SignInAsync(WebApplicationFactory<Program> host, string address, string email, string password)
    {
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Authorization = null;
        http.DefaultRequestHeaders.Add(ClientAddresses.Header, address);
        return await http.PostAsJsonAsync("/auth/login", new { email, password }, Cancellation);
    }

    private static async Task ShouldBeLimitedAsync(HttpResponseMessage response)
    {
        using (response)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldNotBeNull().ShouldBeGreaterThan(TimeSpan.Zero);
            (await ProblemAsync(response)).Extensions[ErrorResponses.ErrorCodeKey]!.ToString().ShouldBe(RateLimiting.LimitedErrorCode);
        }
    }

    private static async Task<ProblemDetails> ProblemAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Cancellation)).ShouldNotBeNull();
}
