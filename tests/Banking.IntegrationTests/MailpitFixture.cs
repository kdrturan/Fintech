using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

[assembly: AssemblyFixture(typeof(Banking.IntegrationTests.MailpitFixture))]

namespace Banking.IntegrationTests;

public sealed record MailAddressDto(string Name, string Address);

public sealed record MailDto(string MessageID, MailAddressDto From, MailAddressDto[] To, string Subject, string Text);

/// <summary>
/// One disposable Mailpit shared by every test in the assembly: a real SMTP server that keeps what it is given, and an
/// HTTP API to ask for it. Tests stay apart by the recipient: every user id is new. It takes e-mails for
/// <see cref="TakenDomain"/> only and refuses any other recipient with 550, as a server does for a mailbox that is gone.
/// </summary>
public sealed class MailpitFixture : IAsyncLifetime
{
    public const string TakenDomain = "customers.banking.invalid";

    private const ushort Smtp = 1025;

    private const ushort Http = 8025;

    private readonly IContainer _container = new ContainerBuilder("axllent/mailpit:v1.34")
        .WithPortBinding(Smtp, assignRandomHostPort: true)
        .WithPortBinding(Http, assignRandomHostPort: true)
        .WithEnvironment("MP_SMTP_ALLOWED_RECIPIENTS", $"@{TakenDomain.Replace(".", "\\.", StringComparison.Ordinal)}$")
        .WithEnvironment("MP_MAX_MESSAGES", "0")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request.ForPort(Http).ForPath("/readyz")))
        .Build();

    private readonly HttpClient _http = new();

    public string Host => _container.Hostname;

    public int SmtpPort => _container.GetMappedPublicPort(Smtp);

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _http.BaseAddress = new UriBuilder("http", Host, _container.GetMappedPublicPort(Http)).Uri;
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return _container.DisposeAsync();
    }

    /// <summary>Every e-mail one user was sent, at the address a stand-in directory makes of their id.</summary>
    public Task<IReadOnlyList<MailDto>> SentToAsync(Guid userId) => SentToAsync($"{userId:N}@{TakenDomain}");

    /// <summary>Every e-mail sent to one address.</summary>
    public async Task<IReadOnlyList<MailDto>> SentToAsync(string address)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var query = Uri.EscapeDataString($"to:{address}");
        var found = await _http.GetFromJsonAsync<SearchDto>(new Uri($"/api/v1/search?query={query}", UriKind.Relative), cancellation);

        var mails = new List<MailDto>();
        foreach (var summary in found!.Messages)
        {
            mails.Add((await _http.GetFromJsonAsync<MailDto>(new Uri($"/api/v1/message/{summary.ID}", UriKind.Relative), cancellation))!);
        }

        return mails;
    }

    private sealed record SummaryDto(string ID);

    private sealed record SearchDto(SummaryDto[] Messages);
}
