namespace Banking.Web.RateLimiting;

public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimits";

    public const string ConnectionStringName = "Valkey";

    /// <summary>Off in most tests, which send more requests in a second than any customer would.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>From <c>ConnectionStrings:Valkey</c>, such as <c>localhost:6379</c>.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Starts every key, so that several applications, or several test classes, can share one Valkey.</summary>
    public string KeyPrefix { get; set; } = "rl";

    /// <summary>Changes to the defaults of <see cref="RateLimitPolicies"/>, by policy name.</summary>
    public Dictionary<string, RateLimitOverride> Policies { get; } = [];

    /// <summary>The policy as the defaults and the configuration make it together.</summary>
    public RateLimitPolicy Policy(string name)
    {
        var policy = RateLimitPolicies.Defaults.SingleOrDefault(candidate => candidate.Name == name)
            ?? throw new ArgumentException($"There is no rate limit policy '{name}'.", nameof(name));

        return Policies.TryGetValue(name, out var changed)
            ? policy with { PermitLimit = changed.PermitLimit ?? policy.PermitLimit, Window = changed.Window ?? policy.Window }
            : policy;
    }
}

public sealed class RateLimitOverride
{
    public int? PermitLimit { get; set; }

    public TimeSpan? Window { get; set; }
}
