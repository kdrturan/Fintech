using Banking.Modules.Transfers.Domain;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Banking.Modules.Transfers.Infrastructure.Persistence;

internal sealed class TransferConfiguration : IEntityTypeConfiguration<Transfer>
{
    public const string CreatedAt = nameof(CreatedAt);

    public const string Version = nameof(Version);

    // What the recovery job knows about its own failures (5.8): not the transfer's business, so not in the domain.
    public const string RecoveryAttempts = nameof(RecoveryAttempts);

    public const string RecoveryError = nameof(RecoveryError);

    public const string RecoverySetAsideAt = nameof(RecoverySetAsideAt);

    public void Configure(EntityTypeBuilder<Transfer> builder)
    {
        builder.ToTable("transfers");

        builder.HasKey(transfer => transfer.Id);
        builder.Property(transfer => transfer.Id)
            .HasConversion(id => id.Value, value => new TransferId(value))
            .ValueGeneratedNever();

        // Plain ids: users belong to Identity and accounts to the Ledger, so there is no foreign key across schemas.
        builder.Property(transfer => transfer.RequestedBy);
        builder.Property(transfer => transfer.SourceAccountId);
        builder.Property(transfer => transfer.DestinationAccountId);

        builder.ComplexProperty(transfer => transfer.Amount, money =>
        {
            money.Property(value => value.Amount).HasColumnName("amount").HasPrecision(19, 4);
            money.Property(value => value.Currency)
                .HasColumnName("currency")
                .HasConversion(currency => currency.Code, code => Currency.FromCode(code))
                .HasMaxLength(3)
                .IsFixedLength();
        });

        builder.Property(transfer => transfer.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(transfer => transfer.FailureReason).HasMaxLength(100);

        // Not a column: the context turns the events into outbox rows when it saves (TransfersDbContext). EF Core would
        // skip a list of interfaces on its own; saying so here keeps it that way if the type ever changes.
        builder.Ignore(transfer => transfer.Events);

        builder.Property<DateTimeOffset>(CreatedAt).HasDefaultValueSql("now()");

        // Optimistic concurrency: PostgreSQL's xmin system column changes on every update of the row.
        // A save whose xmin no longer matches fails instead of silently overwriting. See docs/adr/0011.
        builder.Property<uint>(Version).IsRowVersion();

        builder.Property<int>(RecoveryAttempts).HasDefaultValue(0);
        builder.Property<string?>(RecoveryError).HasMaxLength(1000);
        builder.Property<DateTimeOffset?>(RecoverySetAsideAt);

        // The recovery job looks for old pending transfers.
        builder.HasIndex(transfer => transfer.Status);
    }
}
