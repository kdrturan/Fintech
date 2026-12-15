using Microsoft.Extensions.Options;

namespace Banking.Gateway;

/// <summary>Where the services behind the gateway listen. Which paths go to which is code: <see cref="GatewayRoutes"/>.</summary>
public sealed class UpstreamOptions
{
    public const string SectionName = "Upstreams";

    /// <summary>The monolith, <c>Banking.Api</c>.</summary>
    public Uri? Bank { get; set; }

    /// <summary><c>Banking.Notifications.Service</c>.</summary>
    public Uri? Notifications { get; set; }

    /// <summary>Customers' tokens and passwords travel on these addresses. Plain http only where the network itself is trusted.</summary>
    public bool AllowHttp { get; set; }

    /// <summary>
    /// How long a service may stay silent before the caller gets a 504. The gateway never tries again by itself: it cannot
    /// know whether the money moved. The customer can, with the same Idempotency-Key.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>A gateway that does not know where to send requests should not start, rather than answer each with a 503.</summary>
internal sealed class UpstreamOptionsValidation : IValidateOptions<UpstreamOptions>
{
    public ValidateOptionsResult Validate(string? name, UpstreamOptions options)
    {
        var failures = new List<string>();
        Check(nameof(options.Bank), options.Bank);
        Check(nameof(options.Notifications), options.Notifications);

        if (options.Timeout <= TimeSpan.Zero)
        {
            failures.Add($"{UpstreamOptions.SectionName}:{nameof(options.Timeout)} must be positive.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);

        void Check(string key, Uri? address)
        {
            if (address is not { IsAbsoluteUri: true } || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{UpstreamOptions.SectionName}:{key} must be an absolute http or https address.");
            }
            else if (address.Scheme == Uri.UriSchemeHttp && !options.AllowHttp)
            {
                failures.Add($"{UpstreamOptions.SectionName}:{key} must be https, unless {UpstreamOptions.SectionName}:{nameof(options.AllowHttp)} is set.");
            }
        }
    }
}
