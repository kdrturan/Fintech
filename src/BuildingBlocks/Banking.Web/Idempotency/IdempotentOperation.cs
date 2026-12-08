using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Banking.Web.Idempotency;

/// <summary>
/// The id of what an idempotent request does, worked out from who sent it and its <c>Idempotency-Key</c>. A retry with
/// the same key therefore asks for the same operation even after the key itself is gone (given back by the cleanup, or
/// forgotten a day after it finished), and the operation's own unique id keeps it from being done twice.
/// </summary>
public static class IdempotentOperation
{
    /// <summary>
    /// For an action marked <see cref="IdempotentAttribute"/>. <paramref name="operation"/> names what the action does,
    /// so that one key used on two different actions does not ask for the same id twice.
    /// </summary>
    public static Guid Id(HttpContext httpContext, string operation)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var key = httpContext.Features.Get<IdempotencyKeyFeature>()
            ?? throw new InvalidOperationException("Only an action marked [Idempotent] has an idempotent operation.");
        return Id(key.UserId, key.Key, operation);
    }

    /// <summary>A UUIDv8 (RFC 9562) made of the SHA-256 of the three: the same three always give the same id.</summary>
    public static Guid Id(Guid userId, string key, string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        // The key comes last and a header cannot hold a line break, so no two different triples can read the same.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{operation}\n{userId:D}\n{key}"));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}

/// <summary>Set by the <see cref="IdempotencyFilter"/> once it has claimed the key for this request.</summary>
internal sealed record IdempotencyKeyFeature(Guid UserId, string Key);
