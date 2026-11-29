using System.Collections.Concurrent;
using Banking.Messaging.Inbox;
using Banking.Modules.Transfers.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Banking.IntegrationTests;

/// <summary>
/// A consumer of the tests' own, built the way a module's will be (Notifications in 4.5, Audit in 4.6): its own schema,
/// its inbox, and a table for what it did. It listens to the transfer events.
/// </summary>
public sealed class ConsumerProbeDbContext(DbContextOptions<ConsumerProbeDbContext> options) : DbContext(options)
{
    public const string Schema = "consumer_probe";

    public const string ConsumerName = "probe";

    public DbSet<HandledEvent> Handled => Set<HandledEvent>();

    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.Entity<HandledEvent>(handled => handled.HasKey(row => row.MessageId));
        modelBuilder.AddInbox();
    }
}

/// <summary>What the probe's handler did with a message: the change a real consumer would make.</summary>
public sealed class HandledEvent
{
    public Guid MessageId { get; set; }

    public string Type { get; set; } = string.Empty;

    public Guid TransferId { get; set; }
}

/// <summary>How the probe's handler behaves in the current test, and what it saw.</summary>
public sealed class ProbeBehavior
{
    private readonly ConcurrentDictionary<Guid, byte> _alwaysFails = new();

    private int _failuresLeft;

    /// <summary>Every delivery that reached the handler, in order.</summary>
    public ConcurrentQueue<Guid> Deliveries { get; } = new();

    /// <summary>Runs inside the handler, after the inbox row was written and before the change.</summary>
    public Func<Task>? BeforeHandling { get; set; }

    public void FailNext(int times) => _failuresLeft = times;

    public void AlwaysFail(Guid messageId) => _alwaysFails[messageId] = 0;

    public void Reset()
    {
        _alwaysFails.Clear();
        _failuresLeft = 0;
        Deliveries.Clear();
        BeforeHandling = null;
    }

    public bool ShouldFail(Guid messageId) =>
        _alwaysFails.ContainsKey(messageId) || Interlocked.Decrement(ref _failuresLeft) >= 0;
}

public sealed class ProbeHandler(ConsumerProbeDbContext db, ProbeBehavior behavior) : IMessageHandler<ConsumerProbeDbContext>
{
    public async Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        behavior.Deliveries.Enqueue(message.Id);

        if (behavior.BeforeHandling is { } beforeHandling)
        {
            await beforeHandling();
        }

        if (behavior.ShouldFail(message.Id))
        {
            throw new InvalidOperationException($"Simulated failure handling {message.Id}.");
        }

        var completed = message.Read<TransferCompleted>();
        db.Handled.Add(new HandledEvent { MessageId = message.Id, Type = message.Type, TransferId = completed.TransferId });
    }
}
