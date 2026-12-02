using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Banking.Web.RateLimiting;

public enum RateLimitOutcome
{
    Allowed,

    /// <summary>Over the limit: 429, try again after <see cref="RateLimitDecision.RetryAfter"/>.</summary>
    Limited,

    /// <summary>Valkey could not be asked and the policy fails closed: 503.</summary>
    Unavailable,
}

public readonly record struct RateLimitDecision(RateLimitOutcome Outcome, TimeSpan RetryAfter)
{
    public static RateLimitDecision Allowed { get; } = new(RateLimitOutcome.Allowed, TimeSpan.Zero);

    public bool IsAllowed => Outcome == RateLimitOutcome.Allowed;
}

/// <summary>
/// Counts requests in Valkey, so that every instance of the application counts against the same limit: with three
/// instances and counters in each one's memory, "10 a minute" would be 30. Each check is one Lua script, run by Valkey
/// as a single step: two instances checking the same key at the same moment cannot both take the last permit. The time
/// is Valkey's too (<c>TIME</c>), one clock for every instance.
/// </summary>
public sealed partial class BankingRateLimiter(
    ValkeyConnection valkey,
    IOptions<RateLimitOptions> options,
    RateLimitMetrics metrics,
    ILogger<BankingRateLimiter> logger)
{
    /// <summary>
    /// ARGV: window in milliseconds, limit, a member unique to this attempt. Returns {1, 0} if allowed, or {0, milliseconds
    /// until the oldest attempt leaves the window}.
    /// </summary>
    private const string SlidingWindow = """
        local time = redis.call('TIME')
        local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
        local window = tonumber(ARGV[1])
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now - window)
        if redis.call('ZCARD', KEYS[1]) < tonumber(ARGV[2]) then
            redis.call('ZADD', KEYS[1], now, ARGV[3])
            redis.call('PEXPIRE', KEYS[1], window)
            return {1, 0}
        end
        local oldest = redis.call('ZRANGE', KEYS[1], 0, 0, 'WITHSCORES')
        return {0, tonumber(oldest[2]) + window - now}
        """;

    /// <summary>
    /// ARGV: window in milliseconds, capacity. The bucket refills by capacity per window. Returns {1, 0} if a token was
    /// taken, or {0, milliseconds until the next token}. A bucket untouched for a window is full and needs no key.
    /// </summary>
    private const string TokenBucket = """
        local time = redis.call('TIME')
        local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
        local window = tonumber(ARGV[1])
        local capacity = tonumber(ARGV[2])
        local rate = capacity / window
        local state = redis.call('HMGET', KEYS[1], 'tokens', 'at')
        local tokens = tonumber(state[1]) or capacity
        local at = tonumber(state[2]) or now
        tokens = math.min(capacity, tokens + math.max(0, now - at) * rate)
        local allowed, retry = 0, 0
        if tokens >= 1 then
            tokens = tokens - 1
            allowed = 1
        else
            retry = math.ceil((1 - tokens) / rate)
        end
        redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'at', now)
        redis.call('PEXPIRE', KEYS[1], window)
        return {allowed, retry}
        """;

    public async Task<RateLimitDecision> TryAcquireAsync(string policyName, string partition, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return RateLimitDecision.Allowed;
        }

        var policy = options.Value.Policy(policyName);
        try
        {
            var database = await valkey.GetDatabaseAsync(cancellationToken);
            var window = (long)policy.Window.TotalMilliseconds;
            var result = (RedisResult[])(await (policy.Algorithm == RateLimitAlgorithm.SlidingWindow
                ? database.ScriptEvaluateAsync(SlidingWindow, [Key(policy, partition)], [window, policy.PermitLimit, Guid.NewGuid().ToString("N")])
                : database.ScriptEvaluateAsync(TokenBucket, [Key(policy, partition)], [window, policy.PermitLimit])))!;

            if ((long)result[0] == 1)
            {
                return RateLimitDecision.Allowed;
            }

            metrics.Rejected(policy, RateLimitMetrics.LimitExceeded);
            LogLimited(policy.Name);
            return new RateLimitDecision(RateLimitOutcome.Limited, TimeSpan.FromMilliseconds((long)result[1]));
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            if (policy.WhenUnavailable == RateLimitFailure.Closed)
            {
                metrics.Rejected(policy, RateLimitMetrics.StoreUnavailable);
                LogRefused(policy.Name, exception);
                return new RateLimitDecision(RateLimitOutcome.Unavailable, TimeSpan.Zero);
            }

            metrics.Unchecked(policy);
            LogUnchecked(policy.Name, exception);
            return RateLimitDecision.Allowed;
        }
    }

    /// <summary>
    /// Forgets the attempts counted for <paramref name="partition"/>, as after a successful sign-in: the attempts before it
    /// were the customer's own. Best effort: if Valkey cannot be reached, the attempts leave with the window.
    /// </summary>
    public async Task ResetAsync(string policyName, string partition, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        var policy = options.Value.Policy(policyName);
        try
        {
            var database = await valkey.GetDatabaseAsync(cancellationToken);
            await database.KeyDeleteAsync(Key(policy, partition));
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            LogResetFailed(policy.Name, exception);
        }
    }

    /// <summary>
    /// The partition is hashed: an address or an e-mail address is personal data, and Valkey has no business keeping it.
    /// A hash is a pseudonym, not anonymity (whoever reads Valkey could hash every IPv4 address and compare), but the key
    /// lives no longer than its window.
    /// </summary>
    private string Key(RateLimitPolicy policy, string partition)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(partition)), 0, 16);
        return $"{options.Value.KeyPrefix}:{policy.Name}:{hash}";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Rate limit {Policy} reached.")]
    private partial void LogLimited(string policy);

    [LoggerMessage(Level = LogLevel.Error, Message = "Rate limit {Policy} could not be checked; the request is refused.")]
    private partial void LogRefused(string policy, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate limit {Policy} could not be checked; the request goes through unlimited.")]
    private partial void LogUnchecked(string policy, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rate limit {Policy} could not be reset.")]
    private partial void LogResetFailed(string policy, Exception exception);
}
