using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using Banking.SharedKernel;

namespace Banking.Modules.Notifications.Application;

/// <summary>
/// Where a page of notifications ended, as text a client sends back unchanged. The same idea as the Ledger's entry
/// cursor; modules share no code but the building blocks, so each has its own. Not secret and not signed: it is a
/// position, never a permission.
/// </summary>
internal static class NotificationCursor
{
    public static Error Invalid { get; } =
        new("notifications.invalid_cursor", "The cursor is not valid. Use the nextCursor of a previous page.", ErrorType.Validation);

    public static string Encode(long position)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, position);
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryDecode(string cursor, out long position)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        var status = Base64Url.DecodeFromChars(cursor, bytes, out _, out var written);
        var decoded = status == OperationStatus.Done && written == sizeof(long);

        position = decoded ? BinaryPrimitives.ReadInt64BigEndian(bytes) : 0;
        return decoded;
    }
}
