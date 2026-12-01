using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Banking.Modules.Audit.Domain;

/// <summary>
/// Links the audit records into a chain in which a change cannot go unnoticed. Each record's hash covers the hash of the
/// record before it, so changing, removing or moving one record breaks the link of the next.
/// <para>
/// The hash is an HMAC-SHA256 under a key the database never sees. A plain SHA-256 would only stop the careless: whoever
/// can change a row can also compute new hashes for it and for every row after it. Without the key nobody can, not even
/// the owner of the database.
/// </para>
/// </summary>
public sealed class AuditChain
{
    /// <summary>The length of every hash in the chain: SHA-256.</summary>
    public const int HashSize = 32;

    /// <summary>As long as the hash; a shorter key would be the weakest part.</summary>
    public const int MinimumKeySize = 32;

    // The first bytes of every hash input. Should the layout below ever change, a new label keeps old and new hashes from
    // being mistaken for each other.
    private static readonly byte[] Format = "banking.audit.v1"u8.ToArray();

    // Every field starts with one of these, so that a missing value never reads the same as an empty one.
    private const byte Present = 1;

    private static ReadOnlySpan<byte> Missing => [0];

    private readonly byte[] _key;

    public AuditChain(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < MinimumKeySize)
        {
            throw new ArgumentException($"The chain key needs at least {MinimumKeySize} bytes; this one has {key.Length}.", nameof(key));
        }

        _key = [.. key];
    }

    /// <summary>What the first record of the chain links to: no record, written as zeros.</summary>
    public static byte[] Genesis => new byte[HashSize];

    /// <summary>Makes <paramref name="record"/> the next link after the record whose hash is <paramref name="previousHash"/>.</summary>
    public void Append(AuditRecord record, byte[] previousHash)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(previousHash);
        if (previousHash.Length != HashSize)
        {
            throw new ArgumentException($"A hash in the chain has {HashSize} bytes.", nameof(previousHash));
        }

        if (record.Hash is not null)
        {
            throw new InvalidOperationException($"Record {record.MessageId} is already in the chain.");
        }

        record.Link([.. previousHash], HashOf(record, previousHash));
    }

    /// <summary>Checks one record against the hash of the record read before it.</summary>
    public AuditLink Check(AuditRecord record, byte[] previousHash)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(previousHash);

        if (record.PreviousHash is null || record.Hash is null)
        {
            return AuditLink.Unsealed;
        }

        if (!record.PreviousHash.AsSpan().SequenceEqual(previousHash))
        {
            return AuditLink.Broken;
        }

        // Compared in constant time, as every MAC is by habit: how long a comparison takes must not tell how much matched.
        return CryptographicOperations.FixedTimeEquals(HashOf(record, record.PreviousHash), record.Hash)
            ? AuditLink.Intact
            : AuditLink.Altered;
    }

    /// <summary>
    /// The HMAC of the previous hash and of every field. Each field is written with its length, or as missing: without
    /// that, "ab" + "c" and "a" + "bc" would be the same bytes, and a character could move from one field to the next
    /// without changing the hash.
    /// </summary>
    private byte[] HashOf(AuditRecord record, ReadOnlySpan<byte> previousHash)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        hmac.AppendData(Format);
        hmac.AppendData(previousHash);
        Write(hmac, record.MessageId);
        Write(hmac, record.EventType);
        Write(hmac, record.OccurredAt);
        Write(hmac, record.ActorId);
        Write(hmac, record.UserId);
        Write(hmac, record.Subject);
        Write(hmac, record.Payload);
        return hmac.GetHashAndReset();
    }

    private static void Write(IncrementalHash hmac, Guid? value)
    {
        if (value is not { } id)
        {
            hmac.AppendData(Missing);
            return;
        }

        Span<byte> bytes = stackalloc byte[17];
        bytes[0] = Present;
        id.TryWriteBytes(bytes[1..], bigEndian: true, out _);
        hmac.AppendData(bytes);
    }

    // Milliseconds: what the message header carries, and what the database gives back unchanged.
    private static void Write(IncrementalHash hmac, DateTimeOffset? value)
    {
        if (value is not { } time)
        {
            hmac.AppendData(Missing);
            return;
        }

        Span<byte> bytes = stackalloc byte[9];
        bytes[0] = Present;
        BinaryPrimitives.WriteInt64BigEndian(bytes[1..], time.ToUnixTimeMilliseconds());
        hmac.AppendData(bytes);
    }

    private static void Write(IncrementalHash hmac, string? value)
    {
        if (value is null)
        {
            hmac.AppendData(Missing);
            return;
        }

        var text = Encoding.UTF8.GetBytes(value);
        Span<byte> header = stackalloc byte[5];
        header[0] = Present;
        BinaryPrimitives.WriteInt32BigEndian(header[1..], text.Length);
        hmac.AppendData(header);
        hmac.AppendData(text);
    }
}
