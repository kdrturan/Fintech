using Banking.Modules.Ledger.Infrastructure.Reconciliation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Banking.Modules.Ledger.Infrastructure.Persistence.Configurations;

internal sealed class ReconciliationRunConfiguration : IEntityTypeConfiguration<ReconciliationRun>
{
    public void Configure(EntityTypeBuilder<ReconciliationRun> builder)
    {
        builder.ToTable("reconciliation_runs");
        builder.HasKey(run => run.Id);
        builder.Property(run => run.Id).ValueGeneratedNever();

        // One run a day, whichever instance gets there first (faz-5-kararlar §6).
        builder.HasIndex(run => run.BusinessDate).IsUnique();

        builder.HasMany(run => run.Differences)
            .WithOne()
            .HasForeignKey("RunId")
            .IsRequired()
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ReconciliationDifferenceConfiguration : IEntityTypeConfiguration<ReconciliationDifference>
{
    public void Configure(EntityTypeBuilder<ReconciliationDifference> builder)
    {
        builder.ToTable("reconciliation_differences");
        builder.HasKey(difference => difference.Id);

        builder.Property(difference => difference.Kind).HasConversion<string>().HasMaxLength(32);
        builder.Property(difference => difference.Currency).HasMaxLength(3).IsFixedLength();
        builder.Property(difference => difference.Expected).HasPrecision(MoneyMapping.Precision, MoneyMapping.Scale);
        builder.Property(difference => difference.Actual).HasPrecision(MoneyMapping.Precision, MoneyMapping.Scale);
    }
}
