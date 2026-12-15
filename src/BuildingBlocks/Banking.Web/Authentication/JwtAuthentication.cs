using Banking.Web.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Banking.Web.Authentication;

public static class JwtAuthentication
{
    /// <summary>The claims this API reads. Kept as the short JWT names; see <c>MapInboundClaims</c> below.</summary>
    public const string UserIdClaim = "sub";

    public const string RoleClaim = "role";

    /// <summary>The HTTP client a service that reads <see cref="JwtSettings.JwksUrl"/> fetches the keys with.</summary>
    public const string JwksClientName = "Banking.Jwks";

    /// <summary>
    /// How often a service that reads the JWKS fetches it even when nothing asks it to. A token that names an unknown
    /// key makes it fetch sooner; this is the longest an added key stays unseen.
    /// </summary>
    public static readonly TimeSpan JwksRefreshInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Accepts access tokens issued by the Identity module, and makes every endpoint require one unless it is marked
    /// <c>[AllowAnonymous]</c>. Settings are checked when the application starts, not here, so tools that build the
    /// host without running it (<c>dotnet ef</c>) work without a key; the application itself refuses to start without one.
    /// </summary>
    public static IServiceCollection AddJwtAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<JwtSettings>()
            .Bind(configuration.GetSection(JwtSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<JwtSettings>, JwtSettingsValidation>());

        // Used only with Jwt:JwksUrl. Connections are renewed every few minutes, so a moved issuer is found again.
        services.AddHttpClient(JwksClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // Users' tokens by default; services' tokens only where an endpoint asks for them (ServiceScopeAttribute).
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer()
            .AddJwtBearer(ServiceAuthentication.Scheme);
        services.TryAddSingleton<SigningKeySource>();

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtSettings>, SigningKeySource>((options, jwt, keys) =>
                Configure(options, jwt.Value, jwt.Value.Audience, UserIdClaim, keys));

        services.AddOptions<JwtBearerOptions>(ServiceAuthentication.Scheme)
            .Configure<IOptions<JwtSettings>, SigningKeySource>((options, jwt, keys) =>
                Configure(options, jwt.Value, jwt.Value.ServiceAudience, ServiceAuthentication.ClientIdClaim, keys));

        // Secure by default: an endpoint someone forgets to protect is still protected.
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        return services;
    }

    /// <summary>The same for both schemes but the audience: same issuer, same keys, same algorithm.</summary>
    private static void Configure(JwtBearerOptions options, JwtSettings settings, string audience, string nameClaim, SigningKeySource keys)
    {
        // Where tokens are issued the keys are at hand; a service that only checks tokens fetches them.
        options.ConfigurationManager = keys.Jwks;

        // Keep "sub" and "role" as they are in the token instead of renaming them to long XML claim URIs.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = settings.Issuer,
            ValidAudience = audience,

            // Each key carries its id, so a token's "kid" picks its key. A token without one (issued before
            // phase 6, for 15 minutes at most) is tried against every key.
            IssuerSigningKeys = settings.LocalValidationKeys(),

            // Only the algorithm we sign with. Without this, a token signed by the same key with another RSA
            // algorithm, such as PS256, would be accepted too.
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],

            NameClaimType = nameClaim,
            RoleClaimType = RoleClaim,

            // The default tolerance for clock differences is 5 minutes, which would let a 15-minute token
            // live for 20. The servers share one clock source, so 30 seconds is enough.
            ClockSkew = TimeSpan.FromSeconds(30),
        };

        // The 401 itself (status and WWW-Authenticate header) stays the handler's; only an expired token is told
        // apart, so the client knows that refreshing will help. Any other failure says no more than "unauthenticated".
        options.Events = new JwtBearerEvents
        {
            OnChallenge = context =>
            {
                if (context.AuthenticateFailure is SecurityTokenExpiredException)
                {
                    context.HttpContext.Items[ProblemDetailsSetup.ErrorCodeItem] = ProblemDetailsSetup.TokenExpired;
                }

                return Task.CompletedTask;
            },
        };
    }

    /// <summary>
    /// The published keys, for a service that reads <see cref="JwtSettings.JwksUrl"/>; null where tokens are issued.
    /// One for both schemes, so the key set is fetched and cached once.
    /// </summary>
    private sealed class SigningKeySource(IOptions<JwtSettings> jwt, IHttpClientFactory httpClients)
    {
        public ConfigurationManager<OpenIdConnectConfiguration>? Jwks { get; } = jwt.Value.JwksUrl is { } url
            ? new ConfigurationManager<OpenIdConnectConfiguration>(
                url.AbsoluteUri,
                new JwksRetriever(jwt.Value.Issuer),
                new HttpDocumentRetriever(httpClients.CreateClient(JwksClientName)) { RequireHttps = !jwt.Value.AllowHttpJwks })
            {
                AutomaticRefreshInterval = JwksRefreshInterval,
            }
            : null;
    }
}
