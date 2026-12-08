using System.Data.Common;
using Banking.Modules.Ledger.Contracts;
using Banking.Modules.Ledger.Infrastructure.Persistence;
using Banking.SharedKernel;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Banking.IntegrationTests;

/// <summary>
/// The Ledger side of idempotency (docs/adr/0012): the same key is posted at most once, however often and
/// however concurrently it arrives. This is what makes the recovery job safe.
/// </summary>
public sealed class LedgerIdempotencyTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    [Fact]
    public async Task Posting_the_same_key_twice_moves_the_money_once()
    {
        var ahmet = await api.OpenAccountWithAsync(100m);
        var ayse = await api.OpenAccountWithAsync(0m);
        var key = Guid.CreateVersion7();

        var first = await api.TransferAsync(key, ahmet, ayse, 30m);
        var second = await api.TransferAsync(key, ahmet, ayse, 30m);

        first.Succeeded.ShouldBeTrue();
        second.Succeeded.ShouldBeTrue();
        (await api.BalanceAsync(ahmet)).ShouldBe(70m);
    }

    [Fact]
    public async Task Concurrent_posts_of_the_same_key_move_the_money_once()
    {
        var ahmet = await api.OpenAccountWithAsync(100m);
        var ayse = await api.OpenAccountWithAsync(0m);
        var key = Guid.CreateVersion7();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => api.TransferAsync(key, ahmet, ayse, 30m)));

        results.ShouldAllBe(result => result.Succeeded);
        (await api.BalanceAsync(ahmet)).ShouldBe(70m);
        (await api.BalanceAsync(ayse)).ShouldBe(30m);
    }

    [Fact]
    public async Task The_same_key_on_different_accounts_is_posted_once_and_the_other_entry_is_refused()
    {
        var ahmet = await api.OpenAccountWithAsync(100m);
        var ayse = await api.OpenAccountWithAsync(0m);
        var mehmet = await api.OpenAccountWithAsync(100m);
        var zeynep = await api.OpenAccountWithAsync(0m);
        var key = Guid.CreateVersion7();

        // No shared account, so the row locks do not order these two; only the unique index stops the second. The key is
        // already posted, with other postings: the second entry is not a retry of the first but another request (5.10).
        var results = await Task.WhenAll(api.TransferAsync(key, ahmet, ayse, 30m), api.TransferAsync(key, mehmet, zeynep, 30m));

        results.Count(result => result.Succeeded).ShouldBe(1);
        results.Single(result => !result.Succeeded).ErrorCode.ShouldBe("idempotency.key_reused");
        ((await api.BalanceAsync(ayse)) + (await api.BalanceAsync(zeynep))).ShouldBe(30m);
    }

    [Fact]
    public async Task An_entry_posted_under_the_key_just_after_this_one_looked_for_it_is_still_compared()
    {
        var ahmet = await api.OpenAccountWithAsync(100m);
        var ayse = await api.OpenAccountWithAsync(0m);
        var mehmet = await api.OpenAccountWithAsync(100m);
        var zeynep = await api.OpenAccountWithAsync(0m);
        var key = Guid.CreateVersion7();

        // Right after this post found the key unused, another one posts it with other postings and commits. This post's
        // insert then hits the unique index: what it finds there is not its own entry, so it is refused like any other.
        var meanwhile = new AfterCommand("idempotency_key", () => api.TransferAsync(key, mehmet, zeynep, 30m));
        await using var host = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<LedgerDbContext>(options => options.AddInterceptors(meanwhile))));
        await using var scope = host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ILedgerApi>()
            .TransferAsync(key, LedgerTestData.Owner, ahmet, ayse, 30m, Currency.TRY.Code, TestContext.Current.CancellationToken);

        meanwhile.Ran.ShouldBeTrue();
        result.ErrorCode.ShouldBe("idempotency.key_reused");
        (await api.BalanceAsync(ahmet)).ShouldBe(100m);
        (await api.BalanceAsync(zeynep)).ShouldBe(30m);
    }

    [Fact]
    public async Task The_same_key_with_another_amount_is_refused()
    {
        var ahmet = await api.OpenAccountWithAsync(100m);
        var ayse = await api.OpenAccountWithAsync(0m);
        var key = Guid.CreateVersion7();

        var first = await api.TransferAsync(key, ahmet, ayse, 30m);
        var second = await api.TransferAsync(key, ahmet, ayse, 40m);

        first.Succeeded.ShouldBeTrue();
        second.ErrorCode.ShouldBe("idempotency.key_reused");
        (await api.BalanceAsync(ahmet)).ShouldBe(70m);
    }

    /// <summary>Runs something once, right after the poster has run its first command containing <paramref name="text"/>.</summary>
    private sealed class AfterCommand(string text, Func<Task> action) : DbCommandInterceptor
    {
        private int _done;

        public bool Ran => _done == 1;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(text, StringComparison.Ordinal) && Interlocked.Exchange(ref _done, 1) == 0)
            {
                await action();
            }

            return result;
        }
    }
}
