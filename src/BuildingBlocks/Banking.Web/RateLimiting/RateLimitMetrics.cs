using System.Diagnostics.Metrics;

namespace Banking.Web.RateLimiting;

/// <summary>
/// <see cref="Rejected"/>: an attack, or a limit set too low? The policy tells which door, the reason whether it was the
/// limit or Valkey. <see cref="Unchecked"/>: requests let through without a check because Valkey was down; while it
/// grows, the limits are off.
/// </summary>
public sealed class RateLimitMetrics
{
    public const string MeterName = "Banking.RateLimiting";

    public const string RejectedName = "banking.rate_limit.rejected";

    public const string UncheckedName = "banking.rate_limit.unchecked";

    public const string PolicyTag = "banking.rate_limit.policy";

    public const string ReasonTag = "error.type";

    /// <summary>The caller went over the limit: 429.</summary>
    public const string LimitExceeded = "limit_exceeded";

    /// <summary>Valkey could not be asked and the policy fails closed: 503.</summary>
    public const string StoreUnavailable = "store_unavailable";

    private readonly Counter<long> _rejected;
    private readonly Counter<long> _unchecked;

    public RateLimitMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        var meter = meters.Create(MeterName);
        _rejected = meter.CreateCounter<long>(RejectedName, unit: "{request}", description: "Requests refused by a rate limit.");
        _unchecked = meter.CreateCounter<long>(UncheckedName, unit: "{request}", description: "Requests let through unchecked because the rate limit store was unavailable.");
    }

    internal void Rejected(RateLimitPolicy policy, string reason) =>
        _rejected.Add(1, new KeyValuePair<string, object?>(PolicyTag, policy.Name), new KeyValuePair<string, object?>(ReasonTag, reason));

    internal void Unchecked(RateLimitPolicy policy) => _unchecked.Add(1, new KeyValuePair<string, object?>(PolicyTag, policy.Name));
}
