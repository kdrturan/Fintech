using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Banking.Gateway;

/// <summary>
/// What customers can reach, and nothing else. A list of what is allowed, not of what is forbidden: <c>/internal</c>,
/// <c>/health</c> and whatever a service adds next stay inside until somebody adds them here, and no spelling of a
/// forbidden path (<c>//internal</c>, <c>/INTERNAL</c>, <c>/auth/..%2Finternal</c>) has a rule to slip past.
/// In code, not in configuration: opening the bank to the internet goes through a review, like any other change.
/// </summary>
internal static class GatewayRoutes
{
    public const string Bank = "bank";

    public const string Notifications = "notifications";

    /// <summary>The first segment of every public path, and who answers it. Everything under it goes the same way.</summary>
    private static readonly (string Segment, string Upstream)[] Public =
    [
        ("auth", Bank),
        ("me", Bank),
        ("accounts", Bank),
        ("transfers", Bank),
        ("notifications", Notifications),
    ];

    public static IProxyConfigProvider From(IOptions<UpstreamOptions> options)
    {
        var upstreams = options.Value;
        return new InMemoryConfigProvider(
            [.. Public.Select(route => new RouteConfig
            {
                RouteId = route.Segment,
                ClusterId = route.Upstream,
                Match = new RouteMatch { Path = $"/{route.Segment}/{{**rest}}" },
            })],
            [Cluster(Bank, upstreams.Bank!), Cluster(Notifications, upstreams.Notifications!)]);

        ClusterConfig Cluster(string name, Uri address) => new()
        {
            ClusterId = name,
            Destinations = new Dictionary<string, DestinationConfig> { [name] = new() { Address = address.ToString() } },
            HttpRequest = new ForwarderRequestConfig { ActivityTimeout = upstreams.Timeout },
        };
    }
}
