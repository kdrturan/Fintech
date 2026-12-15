using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using IPNetwork = System.Net.IPNetwork;

namespace Banking.Web.Forwarding;

/// <summary>
/// Behind a proxy every request comes from the proxy's address. The proxy says in <c>X-Forwarded-For</c>, <c>-Proto</c>
/// and <c>-Host</c> where it really came from, and <c>UseForwardedHeaders</c> puts that back in its place: the rate limits
/// count the customer's address again, and links name the address the customer used.
/// <para>
/// Anybody can send these headers, so they are believed only from the addresses in <c>TrustedProxies</c>
/// (<c>:Addresses:0</c>, <c>:Networks:0</c> as CIDR). Without any, they are ignored. ASP.NET Core would trust the
/// machine's own loopback by default; here that too has to be said.
/// </para>
/// </summary>
public static class TrustedProxies
{
    public const string SectionName = "TrustedProxies";

    public static IServiceCollection AddBankingForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionName);
        var addresses = Read(section.GetSection("Addresses"), (string value, out IPAddress? address) => IPAddress.TryParse(value, out address));
        var networks = Read(section.GetSection("Networks"), (string value, out IPNetwork network) => IPNetwork.TryParse(value, out network));

        return services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();

            // With both lists empty the middleware would believe everyone, so then it is told to read nothing.
            options.ForwardedHeaders = addresses.Count + networks.Count == 0
                ? ForwardedHeaders.None
                : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;

            foreach (var address in addresses)
            {
                options.KnownProxies.Add(address!);
            }

            foreach (var network in networks)
            {
                options.KnownIPNetworks.Add(network);
            }
        });
    }

    private delegate bool Parser<T>(string value, out T? parsed);

    /// <summary>A mistyped address stops the application: ignoring it would quietly count every customer as one.</summary>
    private static List<T> Read<T>(IConfigurationSection section, Parser<T> parse) =>
        [.. section.GetChildren().Select(entry => entry.Value is { } value && parse(value, out var parsed)
            ? parsed!
            : throw new InvalidOperationException($"{entry.Path} is not valid: '{entry.Value}'."))];
}
