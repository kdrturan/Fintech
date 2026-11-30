using Banking.Messaging.Outbox;
using Banking.Modules.Identity.Contracts;
using Banking.Modules.Identity.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Banking.Modules.Identity.Infrastructure.Persistence;

/// <summary>
/// The Identity module's tables, all in its own <c>identity</c> schema. ASP.NET Core Identity defines them;
/// this context renames them, seeds the roles and adds the module's own sessions and refresh tokens. Named after the module so it is not confused with
/// Identity's own <c>IdentityDbContext</c>, which it extends.
/// </summary>
public sealed class IdentityModuleDbContext(DbContextOptions<IdentityModuleDbContext> options)
    : IdentityDbContext<User, Role, Guid>(options)
{
    public const string Schema = "identity";

    // Fixed ids and stamps: seed data must be the same every time a migration is generated.
    private static readonly Role[] SeededRoles =
    [
        new() { Id = new Guid("01937a2c-0000-7000-8000-000000000001"), Name = IdentityRoles.Customer, NormalizedName = "CUSTOMER", ConcurrencyStamp = "customer" },
        new() { Id = new Guid("01937a2c-0000-7000-8000-000000000002"), Name = IdentityRoles.Teller, NormalizedName = "TELLER", ConcurrencyStamp = "teller" },
    ];

    public DbSet<Session> Sessions => Set<Session>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    /// <summary>
    /// Saves the changes and, in the same transaction, an outbox row for every event the sessions recorded. ASP.NET Core
    /// Identity saves through here too. What happens to a user (registering, a refused sign-in) has no aggregate of ours
    /// to record it, so <c>UserAccounts</c> adds those messages itself, in the same transaction as the change.
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var (sessions, messages) = WriteEventsToOutbox();
        try
        {
            var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            ForgetEvents(sessions);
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
        var (sessions, messages) = WriteEventsToOutbox();
        try
        {
            var saved = base.SaveChanges(acceptAllChangesOnSuccess);
            ForgetEvents(sessions);
            return saved;
        }
        catch
        {
            TakeBack(messages);
            throw;
        }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        // Identity's own model first; only then can its tables be renamed.
        base.OnModelCreating(builder);

        builder.HasDefaultSchema(Schema);

        builder.Entity<User>(user =>
        {
            user.ToTable("users");

            // Identity names these indexes itself; renamed to match every other index in the database.
            // Note what is unique: the user name, not the e-mail. Identity checks e-mail uniqueness in code only,
            // so registration uses the e-mail as the user name and the database enforces it.
            user.HasIndex(row => row.NormalizedUserName).HasDatabaseName("ix_users_normalized_user_name");
            user.HasIndex(row => row.NormalizedEmail).HasDatabaseName("ix_users_normalized_email");
        });

        builder.Entity<Role>(role =>
        {
            role.ToTable("roles").HasData(SeededRoles);
            role.HasIndex(row => row.NormalizedName).HasDatabaseName("ix_roles_normalized_name");
        });

        builder.Entity<IdentityUserRole<Guid>>().ToTable("user_roles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims");

        // Last, so that constraint names are built from the renamed tables.
        builder.ApplyConfigurationsFromAssembly(typeof(IdentityModuleDbContext).Assembly);
        builder.AddOutbox();
    }

    private (List<Session> Sessions, List<OutboxMessage> Messages) WriteEventsToOutbox()
    {
        var sessions = ChangeTracker.Entries<Session>()
            .Select(entry => entry.Entity)
            .Where(session => session.Events.Count > 0)
            .ToList();

        var messages = sessions.SelectMany(IdentityOutbox.MessagesFor).ToList();
        Outbox.AddRange(messages);
        return (sessions, messages);
    }

    /// <summary>Only after the save: if it fails, the events are still there and the next save writes them.</summary>
    private static void ForgetEvents(List<Session> sessions) => sessions.ForEach(session => session.ClearEvents());

    /// <summary>A failed save must not leave its messages in the change tracker for the next save to publish.</summary>
    private void TakeBack(List<OutboxMessage> messages) =>
        messages.ForEach(message => Entry(message).State = EntityState.Detached);
}
