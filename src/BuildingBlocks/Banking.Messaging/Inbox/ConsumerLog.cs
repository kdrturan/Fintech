using Microsoft.Extensions.Logging;

namespace Banking.Messaging.Inbox;

internal static partial class ConsumerLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Handling message {MessageId} ({Type}) from {Queue} failed; it goes back to the queue.")]
    public static partial void HandlingFailed(ILogger logger, string queue, Guid messageId, string type, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Message {MessageId} ({Type}) from {Queue} can never be handled and goes to the dead letter queue.")]
    public static partial void Unreadable(ILogger logger, string queue, string? messageId, string? type, Exception? exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Message {MessageId} ({Type}) from {Queue} was handled before; acknowledged without handling it again.")]
    public static partial void Duplicate(ILogger logger, string queue, Guid messageId, string type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The subscription to {Queue} was lost; subscribing again shortly.")]
    public static partial void SubscriptionLost(ILogger logger, string queue);

    [LoggerMessage(Level = LogLevel.Error, Message = "Subscribing to {Queue} failed; trying again shortly.")]
    public static partial void SubscribeFailed(ILogger logger, string queue, Exception exception);
}
