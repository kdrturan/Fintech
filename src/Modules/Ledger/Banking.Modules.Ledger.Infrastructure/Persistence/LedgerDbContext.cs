using Banking.Messaging.Outbox;
using Banking.Modules.Ledger.Domain;
using Banking.Modules.Ledger.Infrastructure.Reconciliation;
using Microsoft.EntityFrameworkCore;

namespace Banking.Modules.Ledger.Infrastructure.Persistence;

/// <summary>The Ledger's tables, all in its own <c>ledger</c> schema. No other module reads or writes them. See docs/adr/0003.</summary>
public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : DbContext(options)
{
    public const string Schema = "ledger";

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();

    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    /// <summary>What each night's reconciliation read and found (5.9); its differences come with it.</summary>
    public DbSet<ReconciliationRun> ReconciliationRuns => Set<ReconciliationRun>();

    /// <summary>
    /// Saves the changes and, in the same transaction, an outbox row for every customer account opened and for every
    /// journal entry posted. Every save goes through here, so no code path can move money and forget to tell the
    /// others. Nothing is announced twice: once saved, an account or an entry is no longer new.
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var (entries, messages) = WriteEventsToOutbox();
        try
        {
            var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            ForgetEvents(entries);
            return saved;
        }
        catch
        {
            TakeBack(messages);
            throw;
        }
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        var (entries, messages) = WriteEventsToOutbox();
        try
        {
            var saved = base.SaveChanges(acceptAllChangesOnSuccess);
            ForgetEvents(entries);
            return saved;
        }
        catch
        {
            TakeBack(messages);
            throw;
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(LedgerDbContext).Assembly);
        modelBuilder.AddOutbox();
    }

    private (List<JournalEntry> Entries, List<OutboxMessage> Messages) WriteEventsToOutbox()
    {
        var opened = ChangeTracker.Entries<Account>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => entry.Entity)
            .ToList();

        var posted = ChangeTracker.Entries<JournalEntry>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => entry.Entity)
            .ToList();

        // Every account the save knows, opened or loaded: the poster loads, and locks, each account an entry touches.
        var accounts = ChangeTracker.Entries<Account>().ToDictionary(entry => entry.Entity.Id, entry => entry.Entity);

        var messages = opened.SelectMany(LedgerOutbox.MessagesFor)
            .Concat(posted.SelectMany(entry => LedgerOutbox.MessagesFor(entry, accounts)))
            .ToList();

        Outbox.AddRange(messages);
        return (posted, messages);
    }

    /// <summary>Only after the save: if it fails, the events are still there and the next save writes them.</summary>
    private static void ForgetEvents(List<JournalEntry> entries) => entries.ForEach(entry => entry.ClearEvents());

    /// <summary>
    /// A failed save must not leave its messages waiting in the change tracker: the next save in the same unit of work
    /// would announce money that never moved. The poster also clears the tracker after every post.
    /// </summary>
    private void TakeBack(List<OutboxMessage> messages) =>
        messages.ForEach(message => Entry(message).State = EntityState.Detached);
}
