using System.Net;
using System.Net.Http.Json;
using Banking.Web.Cleanup;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Banking.IntegrationTests;

/// <summary>
/// A key does not live for ever (5.7): it is given back ten minutes after a request that never finished, and forgotten a
/// day after one that did. A retry then reaches the action again. Transfers and deposits work out their own id from the key
/// (5.10), so that retry finds what the first request did instead of moving the money a second time.
/// </summary>
public sealed class ForgottenIdempotencyKeyTests(BankingApiFactory api) : IClassFixture<BankingApiFactory>
{
    private readonly BankingClient _client = api.CreateBankingClient();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_transfer_retried_after_its_key_is_forgotten_is_the_same_transfer()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var key = BankingClient.NewKey();

        using var first = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);
        await ForgetAsync(key);
        using var retry = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        retry.StatusCode.ShouldBe(HttpStatusCode.Created);
        retry.Headers.Contains("Idempotent-Replayed").ShouldBeFalse();
        (await TransferOf(retry)).ShouldBe(await TransferOf(first));
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(70m);
        (await _client.BalanceAsync(ayse.Id)).ShouldBe(30m);
    }

    [Fact]
    public async Task A_transfer_whose_request_died_is_finished_by_a_retry_once_its_key_is_given_back()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var key = BankingClient.NewKey();

        // The money moved, then the request died: the transfer is still Pending and the key is claimed with no answer.
        await using (var crashing = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(CrashingLedger.Install)))
        {
            using var crashed = await new BankingClient(crashing.CreateClient(), _client.Teller)
                .TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);
            crashed.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        }

        await SqlAsync(
            """
            UPDATE idempotency.requests SET status_code = NULL, content_type = NULL, response_body = NULL, completed_at = NULL,
                created_at = now() - interval '11 minutes'
            WHERE key = @key
            """,
            ("key", key));
        await api.Services.GetRequiredService<CleanupRunner>().RunOnceAsync(Cancellation);

        using var retry = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);

        retry.StatusCode.ShouldBe(HttpStatusCode.Created);
        var transfer = (await retry.Content.ReadFromJsonAsync<TransferDto>(Cancellation))!;
        transfer.Status.ShouldBe("Completed");
        (await TransfersFromAsync(ahmet.Id)).ShouldBe([transfer.Id]);
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(70m);
        (await _client.BalanceAsync(ayse.Id)).ShouldBe(30m);
    }

    [Fact]
    public async Task A_rejected_transfer_stays_rejected_for_a_retry_after_its_key_is_forgotten()
    {
        var ahmet = await _client.OpenAccountWithAsync(10m);
        var ayse = await _client.OpenAccountAsync();
        var key = BankingClient.NewKey();

        using var first = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);
        using var deposit = await _client.DepositAsync(ahmet.Id, 100m);
        await ForgetAsync(key);
        using var retry = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);

        // The key stands for one attempt and its outcome, for as long as the transfer is kept, not only as long as the key.
        first.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        retry.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var problem = await BankingClient.ProblemAsync(retry);
        problem.GetProperty("errorCode").GetString().ShouldBe("ledger.insufficient_funds");
        problem.GetProperty("transferId").GetGuid().ShouldBe(await TransferIdOf(first));
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(110m);
    }

    [Fact]
    public async Task A_different_transfer_under_a_forgotten_key_is_refused()
    {
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var key = BankingClient.NewKey();

        using var first = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);
        await ForgetAsync(key);
        using var different = await _client.TransferAsync(ahmet.Id, ayse.Id, 31m, idempotencyKey: key);

        different.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await BankingClient.ErrorCodeAsync(different)).ShouldBe("idempotency.key_reused");
        (await _client.BalanceAsync(ahmet.Id)).ShouldBe(70m);
    }

    [Fact]
    public async Task Two_customers_with_the_same_key_make_two_transfers()
    {
        var (_, other) = await api.CreateOtherCustomerAsync();
        var ahmet = await _client.OpenAccountWithAsync(100m);
        var mehmet = await other.OpenAccountWithAsync(100m);
        var ayse = await _client.OpenAccountAsync();
        var key = BankingClient.NewKey();

        using var mine = await _client.TransferAsync(ahmet.Id, ayse.Id, 30m, idempotencyKey: key);
        using var theirs = await other.TransferAsync(mehmet.Id, ayse.Id, 30m, idempotencyKey: key);

        mine.StatusCode.ShouldBe(HttpStatusCode.Created);
        theirs.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await TransferOf(theirs)).ShouldNotBe(await TransferOf(mine));
        (await _client.BalanceAsync(ayse.Id)).ShouldBe(60m);
    }

    [Fact]
    public async Task A_deposit_retried_after_its_key_is_forgotten_pays_in_once()
    {
        var account = await _client.OpenAccountAsync();
        var key = BankingClient.NewKey();

        using var first = await _client.DepositAsync(account.Id, 50m, idempotencyKey: key);
        await ForgetAsync(key);
        using var retry = await _client.DepositAsync(account.Id, 50m, idempotencyKey: key);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        retry.StatusCode.ShouldBe(HttpStatusCode.OK);
        retry.Headers.Contains("Idempotent-Replayed").ShouldBeFalse();
        (await _client.BalanceAsync(account.Id)).ShouldBe(50m);
        (await _client.ListEntriesAsync(account.Id)).Items.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_different_deposit_under_a_forgotten_key_is_refused()
    {
        var account = await _client.OpenAccountAsync();
        var other = await _client.OpenAccountAsync();
        var key = BankingClient.NewKey();

        using var first = await _client.DepositAsync(account.Id, 50m, idempotencyKey: key);
        await ForgetAsync(key);
        using var more = await _client.DepositAsync(account.Id, 60m, idempotencyKey: key);
        using var elsewhere = await _client.DepositAsync(other.Id, 50m, idempotencyKey: key);

        more.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await BankingClient.ErrorCodeAsync(more)).ShouldBe("idempotency.key_reused");
        elsewhere.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await BankingClient.ErrorCodeAsync(elsewhere)).ShouldBe("idempotency.key_reused");
        (await _client.BalanceAsync(account.Id)).ShouldBe(50m);
        (await _client.BalanceAsync(other.Id)).ShouldBe(0m);
    }

    private static async Task<Guid> TransferOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<TransferDto>(Cancellation))!.Id;

    private static async Task<Guid> TransferIdOf(HttpResponseMessage problem) =>
        (await BankingClient.ProblemAsync(problem)).GetProperty("transferId").GetGuid();

    /// <summary>As the cleanup does to a key a day after its request finished: the stored answer goes with it.</summary>
    private Task ForgetAsync(string key) => SqlAsync("DELETE FROM idempotency.requests WHERE key = @key", ("key", key));

    private async Task<List<Guid>> TransfersFromAsync(Guid accountId)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand("SELECT id FROM transfers.transfers WHERE source_account_id = @account", connection);
        command.Parameters.AddWithValue("account", accountId);
        await using var reader = await command.ExecuteReaderAsync(Cancellation);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(Cancellation))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task SqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync(Cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        (await command.ExecuteNonQueryAsync(Cancellation)).ShouldBe(1);
    }
}
