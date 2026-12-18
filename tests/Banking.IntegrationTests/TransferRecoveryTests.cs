using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Transfers.Domain;
using Banking.Modules.Transfers.Infrastructure;
using Banking.Modules.Transfers.Infrastructure.Persistence;
using Banking.Modules.Transfers.Infrastructure.Recovery;
using Banking.SharedKernel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.IntegrationTests;

/// <summary>
/// A crash can leave a transfer Pending at two points (docs/adr/0003): before the Ledger posted it, or after.
/// The recovery job must finish both, and must move the money exactly once.
/// </summary>
public sealed class TransferRecoveryTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private static readonly TimeSpan LongAgo = TimeSpan.FromHours(1);

    private readonly BankingClient _client = api.CreateBankingClient();

    [Theory]
    [InlineData("TransferRecovery:Interval", "00:00:00")]
    [InlineData("TransferRecovery:StuckAfter", "00:00:00")]
    [InlineData("TransferRecovery:BatchSize", "0")]
    [InlineData("TransferRecovery:BatchSize", "1001")]
    public void Wrong_settings_stop_the_application_from_starting(string key, string value)
    {
        // Before 5.1 a zero interval failed only when the job started its timer, and a zero StuckAfter quietly raced
        // every request still working on its transfer.
        using var misconfigured = api.WithWebHostBuilder(builder => builder.UseSetting(key, value));

        Should.Throw<Exception>(() => misconfigured.Services).Message.ShouldContain(key);
    }

    [Fact]
    public async Task A_transfer_stuck_before_posting_is_completed_and_the_money_moves()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var transfer = await SavePendingTransferAsync(ahmet.Id, ayse.Id, 30m, createdAgo: LongAgo);

        await RunRecoveryAsync();

        (await _client.GetTransferAsync(transfer.Id.Value)).Status.ShouldBe("Completed");
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(70m);
        (await _client.BalanceAsync(ayse.Id)).ShouldBe(30m);
    }

    [Fact]
    public async Task A_transfer_stuck_after_posting_is_completed_without_moving_the_money_again()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var transfer = await SavePendingTransferAsync(ahmet.Id, ayse.Id, 30m, createdAgo: LongAgo);

        // The crash: the Ledger posted, but the process died before the transfer was marked Completed.
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var ledger = scope.ServiceProvider.GetRequiredService<ILedgerApi>();
            (await ledger.TransferAsync(transfer.Id.Value, api.CustomerId, ahmet.Id, ayse.Id, 30m, "TRY", TestContext.Current.CancellationToken))
                .Succeeded.ShouldBeTrue();
        }

        await RunRecoveryAsync();

        (await _client.GetTransferAsync(transfer.Id.Value)).Status.ShouldBe("Completed");
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(70m);
    }

    [Fact]
    public async Task Several_stuck_transfers_are_finished_in_one_round()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var transfers = new List<Transfer>();
        for (var i = 0; i < 3; i++)
        {
            transfers.Add(await SavePendingTransferAsync(ahmet.Id, ayse.Id, 10m, createdAgo: LongAgo));
        }

        await RunRecoveryAsync();

        foreach (var transfer in transfers)
        {
            (await _client.GetTransferAsync(transfer.Id.Value)).Status.ShouldBe("Completed");
        }

        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(70m);
    }

    [Fact]
    public async Task A_failed_transfer_is_final_and_never_retried()
    {
        var ahmet = await _client.OpenAccountWithAsync(10m);
        var ayse = await _client.OpenAccountAsync();
        var transfer = await SavePendingTransferAsync(ahmet.Id, ayse.Id, 30m, createdAgo: LongAgo, failWith: "ledger.insufficient_funds");

        // Ahmet could now pay. Retrying would silently turn a rejected transfer into a completed one.
        using var deposit = await _client.DepositAsync(ahmet.Id, 100m);
        await RunRecoveryAsync();

        (await _client.GetTransferAsync(transfer.Id.Value)).Status.ShouldBe("Failed");
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(110m);
    }

    [Fact]
    public async Task A_young_pending_transfer_is_left_to_its_request()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var transfer = await SavePendingTransferAsync(ahmet.Id, ayse.Id, 30m, createdAgo: TimeSpan.Zero);

        await RunRecoveryAsync();

        (await _client.GetTransferAsync(transfer.Id.Value)).Status.ShouldBe("Pending");
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(100m);
    }

    [Fact]
    public async Task A_transfer_that_fails_every_time_does_not_hold_the_others_back_and_is_set_aside()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var broken = await SavePendingTransferAsync(ahmet.Id, ayse.Id, 10m, createdAgo: LongAgo);
        var fine = await SavePendingTransferAsync(ahmet.Id, ayse.Id, 20m, createdAgo: LongAgo);
        var ledger = new BrokenFor(broken.Id.Value);
        await using var host = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(ledger.Install));
        using var setAside = Meters.Collect<int>(host.Services, TransferMetrics.MeterName, TransferMetrics.SetAside);
        // Nobody has looked yet, and the metric does not pretend otherwise. Made here: the gauge exists once something asks for it.
        host.Services.GetRequiredService<TransferMetrics>();
        await Meters.NoValueAsync(setAside);

        // Before 5.8 the whole round rolled back with it: the fine transfer stayed pending as long as the broken one threw.
        (await RunRecoveryAsync(host)).ShouldBe(1);
        (await _client.GetTransferAsync(fine.Id.Value)).Status.ShouldBe("Completed");
        (await RecoveryAsync(broken.Id.Value)).ShouldBe((1, "InvalidOperationException: Simulated broken transfer.", false));
        (await Meters.ObserveAsync(setAside, _ => true)).ShouldBe(0);

        for (var round = 2; round <= 5; round++)
        {
            await RunRecoveryAsync(host);
        }

        (await RecoveryAsync(broken.Id.Value)).ShouldBe((5, "InvalidOperationException: Simulated broken transfer.", true));
        (await _client.GetTransferAsync(broken.Id.Value)).Status.ShouldBe("Pending");

        // Set aside: no longer tried, so it no longer takes a place in every round.
        var calls = ledger.Calls;
        await RunRecoveryAsync(host);
        ledger.Calls.ShouldBe(calls);

        // The metric says so until a person gives it back.
        (await Meters.ObserveAsync(setAside, _ => true)).ShouldBe(1);
    }

    private async Task<Transfer> SavePendingTransferAsync(Guid from, Guid to, decimal amount, TimeSpan createdAgo, string? failWith = null)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TransfersDbContext>();

        var transfer = Transfer.Create(TransferId.New(), api.CustomerId, from, to, Money.Of(amount, Currency.TRY)).Value;
        if (failWith is not null)
        {
            transfer.Fail(failWith);
        }

        db.Transfers.Add(transfer);
        db.Entry(transfer).Property(TransferConfigurationNames.CreatedAt).CurrentValue = DateTimeOffset.UtcNow - createdAgo;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        return transfer;
    }

    private async Task RunRecoveryAsync()
    {
        await using var scope = api.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<StuckTransferRecovery>().RunOnceAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<int> RunRecoveryAsync(WebApplicationFactory<Program> host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<StuckTransferRecovery>().RunOnceAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>What the recovery job wrote about its failures with this transfer (columns outside the domain).</summary>
    private async Task<(int Attempts, string? Error, bool SetAside)> RecoveryAsync(Guid transferId)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<TransfersDbContext>().Database
            .SqlQuery<RecoveryRow>($"SELECT recovery_attempts AS attempts, recovery_error AS error, recovery_set_aside_at IS NOT NULL AS set_aside FROM transfers.transfers WHERE id = {transferId}")
            .ToListAsync(TestContext.Current.CancellationToken);
        var row = rows.ShouldHaveSingleItem();
        return (row.Attempts, row.Error, row.SetAside);
    }

    private sealed record RecoveryRow(int Attempts, string? Error, bool SetAside);

    /// <summary>The real Ledger, except that one transfer throws every time, as corrupt data would.</summary>
    private sealed class BrokenFor(Guid broken)
    {
        private int _calls;

        public int Calls => _calls;

        public void Install(IServiceCollection services)
        {
            var original = services.Single(descriptor => descriptor.ServiceType == typeof(ILedgerApi));
            var implementation = original.ImplementationType!;
            services.Remove(original);
            services.Add(new ServiceDescriptor(implementation, implementation, original.Lifetime));
            services.Add(new ServiceDescriptor(
                typeof(ILedgerApi),
                provider => new Ledger((ILedgerApi)provider.GetRequiredService(implementation), this),
                original.Lifetime));
        }

        private sealed class Ledger(ILedgerApi inner, BrokenFor owner) : ILedgerApi
        {
            public Task<LedgerPostResult> TransferAsync(
                Guid idempotencyKey,
                Guid requestedBy,
                Guid sourceAccountId,
                Guid destinationAccountId,
                decimal amount,
                string currency,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner._calls);
                return idempotencyKey == owner.Broken
                    ? throw new InvalidOperationException("Simulated broken transfer.")
                    : inner.TransferAsync(idempotencyKey, requestedBy, sourceAccountId, destinationAccountId, amount, currency, cancellationToken);
            }
        }

        private Guid Broken => broken;
    }

    /// <summary>The shadow property's name; the configuration class itself is internal to the module.</summary>
    private static class TransferConfigurationNames
    {
        public const string CreatedAt = "CreatedAt";
    }
}
