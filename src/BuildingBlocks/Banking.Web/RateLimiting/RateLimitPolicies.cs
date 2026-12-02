namespace Banking.Web.RateLimiting;

/// <summary>How the count is kept.</summary>
public enum RateLimitAlgorithm
{
    /// <summary>
    /// Every attempt of the last window is remembered with its time; the oldest leave as the window moves. Exact at the
    /// edges, which matters where each attempt is a guess at a password.
    /// </summary>
    SlidingWindow,

    /// <summary>
    /// A bucket of <see cref="RateLimitPolicy.PermitLimit"/> tokens that refills evenly over the window; each request
    /// takes one. A burst is fine as long as the average holds, which suits ordinary use.
    /// </summary>
    TokenBucket,
}

/// <summary>Whose requests are counted together.</summary>
public enum RateLimitPartition
{
    /// <summary>The caller's address.</summary>
    Address,

    /// <summary>The signed-in user; the address for a caller without a token.</summary>
    UserOrAddress,

    /// <summary>A key the endpoint makes itself, such as the e-mail address it is asked to sign in.</summary>
    Endpoint,
}

/// <summary>What happens when Valkey cannot be asked.</summary>
public enum RateLimitFailure
{
    /// <summary>The request goes through unlimited: customers keep their bank, the limit is off for a while.</summary>
    Open,

    /// <summary>The request is refused (503): where the limit is what stands between an attacker and a password.</summary>
    Closed,
}

public sealed record RateLimitPolicy(
    string Name,
    RateLimitAlgorithm Algorithm,
    RateLimitPartition Partition,
    int PermitLimit,
    TimeSpan Window,
    RateLimitFailure WhenUnavailable);

/// <summary>
/// The limits of faz-5-kararlar §5, with one change: sign-in by e-mail is counted per e-mail and address together, and
/// stops one attempt short of Identity's lockout (5). One address can never lock a customer out, and a customer signing
/// in from elsewhere does not wait for an attacker. Each limit can be changed in configuration,
/// <c>RateLimits:Policies:{name}:PermitLimit</c> and <c>:Window</c>.
/// </summary>
public static class RateLimitPolicies
{
    public const string Login = "login";

    public const string LoginTarget = "login-target";

    public const string Register = "register";

    public const string Refresh = "refresh";

    public const string Money = "money";

    public const string General = "general";

    public static IReadOnlyList<RateLimitPolicy> Defaults { get; } =
    [
        new(Login, RateLimitAlgorithm.SlidingWindow, RateLimitPartition.Address, 10, TimeSpan.FromMinutes(1), RateLimitFailure.Closed),
        new(LoginTarget, RateLimitAlgorithm.SlidingWindow, RateLimitPartition.Endpoint, 4, TimeSpan.FromMinutes(15), RateLimitFailure.Closed),
        new(Register, RateLimitAlgorithm.SlidingWindow, RateLimitPartition.Address, 5, TimeSpan.FromHours(1), RateLimitFailure.Open),
        new(Refresh, RateLimitAlgorithm.SlidingWindow, RateLimitPartition.Address, 30, TimeSpan.FromMinutes(1), RateLimitFailure.Open),
        new(Money, RateLimitAlgorithm.TokenBucket, RateLimitPartition.UserOrAddress, 30, TimeSpan.FromMinutes(1), RateLimitFailure.Open),
        new(General, RateLimitAlgorithm.TokenBucket, RateLimitPartition.UserOrAddress, 300, TimeSpan.FromMinutes(1), RateLimitFailure.Open),
    ];
}
