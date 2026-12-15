using Microsoft.AspNetCore.Authorization;

namespace Banking.Web.Authentication;

/// <summary>
/// Tokens a service gets in its own name (OAuth 2.0 client credentials, 6.3), checked by a scheme of their own. They
/// carry <see cref="JwtSettings.ServiceAudience"/>, which the default scheme does not accept, and users' tokens carry
/// <see cref="JwtSettings.Audience"/>, which this scheme does not accept: neither kind of token works where the other
/// belongs. Same issuer, same keys.
/// </summary>
public static class ServiceAuthentication
{
    public const string Scheme = "Service";

    /// <summary>The service the token was issued to (RFC 9068).</summary>
    public const string ClientIdClaim = "client_id";

    /// <summary>What the service may do: one claim, scopes separated by spaces (RFC 9068).</summary>
    public const string ScopeClaim = "scope";
}

/// <summary>
/// Opens an endpoint to services, and only to services whose token carries the scope. A user's token
/// is refused with 401, as is no token; a service token without the scope with 403.
/// </summary>
/// <remarks>
/// An authorization attribute that brings its own requirement (<see cref="IAuthorizationRequirementData"/>), so no
/// named policy has to be registered for each scope.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class ServiceScopeAttribute : AuthorizeAttribute, IAuthorizationRequirementData
{
    public ServiceScopeAttribute(string scope)
    {
        Scope = scope;

        // Only this scheme reads the token on such an endpoint: whatever the default scheme thought of the caller is
        // replaced by what this one finds.
        AuthenticationSchemes = ServiceAuthentication.Scheme;
    }

    public string Scope { get; }

    public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new ScopeRequirement(Scope)];
}

/// <summary>
/// Met when one of the caller's <c>scope</c> claims names the scope. Its own handler, like ASP.NET Core's role
/// requirement: nothing to register.
/// </summary>
public sealed class ScopeRequirement(string scope) : AuthorizationHandler<ScopeRequirement>, IAuthorizationRequirement
{
    public string Scope { get; } = scope;

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        // One claim with spaces in our tokens; split anyway, so a token that lists them as an array works too.
        var granted = context.User.FindAll(ServiceAuthentication.ScopeClaim)
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (granted.Contains(requirement.Scope, StringComparer.Ordinal))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
