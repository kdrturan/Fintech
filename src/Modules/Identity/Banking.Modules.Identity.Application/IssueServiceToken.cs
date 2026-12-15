using Banking.Modules.Identity.Application.Abstractions;
using Banking.Modules.Identity.Domain;
using Banking.SharedKernel;
using MediatR;

namespace Banking.Modules.Identity.Application;

/// <summary>
/// OAuth 2.0 client credentials (RFC 6749 §4.4): a service proves who it is with its secret and gets a short-lived
/// token. No refresh token: the service still has its secret and simply asks again (§4.4.3).
/// </summary>
/// <param name="ClientId">The service, as it is named in <c>ServiceClients</c>.</param>
/// <param name="ClientSecret">The secret as the service holds it; Identity keeps only its hash.</param>
/// <param name="GrantType">Only <c>client_credentials</c>; checked after the client, so a stranger learns nothing.</param>
/// <param name="Scope">Space-separated, as OAuth writes it; null or empty for every scope the client is given.</param>
public sealed record IssueServiceTokenCommand(string ClientId, string ClientSecret, string? GrantType, string? Scope) : IRequest<Result<ServiceTokenResponse>>;

public sealed record ServiceTokenResponse(string AccessToken, TimeSpan Lifetime, IReadOnlyList<string> Scopes);

public sealed class IssueServiceTokenHandler(IServiceClients clients, IAccessTokenIssuer tokens)
    : IRequestHandler<IssueServiceTokenCommand, Result<ServiceTokenResponse>>
{
    public const string ClientCredentials = "client_credentials";

    public Task<Result<ServiceTokenResponse>> Handle(IssueServiceTokenCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(Issue(request));
    }

    private Result<ServiceTokenResponse> Issue(IssueServiceTokenCommand request)
    {
        // Who is asking comes first: an unknown client learns nothing, not even which grant types there are.
        var client = clients.Authenticate(request.ClientId, request.ClientSecret);
        if (client.IsFailure)
        {
            return client.Error!;
        }

        if (string.IsNullOrEmpty(request.GrantType))
        {
            return IdentityErrors.InvalidRequest;
        }

        if (!string.Equals(request.GrantType, ClientCredentials, StringComparison.Ordinal))
        {
            return IdentityErrors.UnsupportedGrantType;
        }

        // A client may ask for less than it is given, never for more. Asking for less is how a service keeps the token
        // it carries around as weak as the call it makes.
        var asked = (request.Scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList();
        if (asked.Except(client.Value.Scopes, StringComparer.Ordinal).Any())
        {
            return IdentityErrors.InvalidScope;
        }

        var granted = asked.Count > 0 ? asked : [.. client.Value.Scopes];
        var token = tokens.IssueForService(client.Value.Id, granted);
        return new ServiceTokenResponse(token.Token, token.Lifetime, granted);
    }
}
