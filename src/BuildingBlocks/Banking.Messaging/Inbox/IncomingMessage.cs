using System.Text.Json;

namespace Banking.Messaging.Inbox;

/// <summary>A message as a consumer's handler sees it: the same id, type and JSON the publishing module wrote to its outbox.</summary>
public sealed class IncomingMessage(Guid id, string type, string payload)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Guid Id { get; } = id;

    /// <summary>Such as <c>transfers.transfer_completed.v1</c>.</summary>
    public string Type { get; } = type;

    public string Payload { get; } = payload;

    /// <summary>
    /// The payload as the contract it should be. Throws <see cref="UnreadableMessageException"/> if it is not one:
    /// delivering it again would not change that, so the message goes to the dead letter queue at once.
    /// </summary>
    public T Read<T>()
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(Payload, JsonOptions)
                ?? throw new UnreadableMessageException($"Message {Id} ({Type}) has a null payload.");
        }
        catch (JsonException exception)
        {
            throw new UnreadableMessageException($"Message {Id} ({Type}) is not a {typeof(T).Name}: {exception.Message}", exception);
        }
    }
}
