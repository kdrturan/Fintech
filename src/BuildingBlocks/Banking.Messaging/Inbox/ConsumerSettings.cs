using Microsoft.EntityFrameworkCore;

namespace Banking.Messaging.Inbox;

/// <summary>A module's consumer: the name its queues and inbox rows carry, and the event types it wants.</summary>
/// <typeparam name="TContext">The module context the consumer belongs to.</typeparam>
public sealed class ConsumerSettings<TContext>(string name, IReadOnlyList<string> bindings)
    where TContext : DbContext
{
    /// <summary>Lower case letters, digits and underscores, such as <c>notifications</c>.</summary>
    public string Name { get; } = name;

    /// <summary>Routing key patterns on the events exchange, such as <c>transfers.#</c> or <c>ledger.account_credited.v1</c>.</summary>
    public IReadOnlyList<string> Bindings { get; } = bindings;
}
