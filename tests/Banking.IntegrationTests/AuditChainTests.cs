using System.Globalization;
using System.Security.Cryptography;
using Banking.Messaging.Inbox;
using Banking.Modules.Audit.Domain;
using Banking.Modules.Audit.Infrastructure;
using Banking.Modules.Audit.Infrastructure.Chain;
using Banking.Modules.Audit.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Banking.IntegrationTests;

/// <summary>
/// The audit hash chain (4.7) on a real database: how records are linked, and what the verification notices when someone
/// who owns the table goes past the triggers. Every test gets a database of its own, because a test that breaks the chain
/// would break it for the next one. No API and no broker: the records are written the way the consumer writes them, by
/// the inbox processor.
/// </summary>
public sealed class AuditChainTests(PostgresFixture postgres)
{
    private const string Points = "loyalty.points_earned.v1";

    // The shadow property that numbers the records (AuditRecordConfiguration).
    private const string Position = "Position";

    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(AuditChain.MinimumKeySize);

    // The test's database as the owner of audit.records: the only role that can switch its triggers off.
    private string _owner = string.Empty;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_record_is_linked_to_the_one_written_before_it()
    {
        // Batches of two: the verification has to carry the last hash from one batch to the next.
        await using var audit = await NewAuditAsync(batchSize: 2);
        for (var i = 0; i < 5; i++)
        {
            await WriteAsync(audit);
        }

        var chain = await ChainAsync(audit);
        chain[0].Record.PreviousHash.ShouldBe(AuditChain.Genesis);
        for (var i = 1; i < chain.Count; i++)
        {
            chain[i].Record.PreviousHash.ShouldBe(chain[i - 1].Record.Hash);
        }

        var report = await VerifyAsync(audit);
        report.IsIntact.ShouldBeTrue();
        report.Verified.ShouldBe(5);
        report.Unsealed.ShouldBe(0);
        report.LastPosition.ShouldBe(chain[^1].Position);
        report.LastHash.ShouldBe(chain[^1].Record.Hash);
    }

    [Fact]
    public async Task Writers_at_the_same_time_still_form_one_chain()
    {
        await using var audit = await NewAuditAsync();

        // As several instances of the application would, each with its own connection and transaction.
        await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => Task.Run(() => WriteAsync(audit), Cancellation)));

        var chain = await ChainAsync(audit);
        chain.Count.ShouldBe(25);
        chain.Select(row => Convert.ToHexString(row.Record.PreviousHash!)).Distinct().Count().ShouldBe(25);
        (await VerifyAsync(audit)).Verified.ShouldBe(25);
    }

    [Theory]
    [InlineData("change the payload", 0, AuditLink.Altered)]
    [InlineData("change who did it", 0, AuditLink.Altered)]
    [InlineData("remove the record", 1, AuditLink.Broken)]
    public async Task What_the_owner_does_past_the_triggers_does_not_go_unnoticed(string change, int brokenAfter, AuditLink problem)
    {
        await using var audit = await NewAuditAsync();
        for (var i = 0; i < 5; i++)
        {
            await WriteAsync(audit);
        }

        var chain = await ChainAsync(audit);
        var target = chain[2].Position;

        // 4.6 measured it: the owner of the table can switch its triggers off.
        await AsOwnerPastTheTriggersAsync(change switch
        {
            "change the payload" => $"UPDATE audit.records SET payload = '{{\"points\":5000}}' WHERE position = {target}",
            "change who did it" => $"UPDATE audit.records SET actor_id = {Guid.CreateVersion7()} WHERE position = {target}",
            _ => $"DELETE FROM audit.records WHERE position = {target}",
        });

        // A changed record no longer matches its own hash; after a removed one, the next names a record that is not there.
        var report = await VerifyAsync(audit);
        report.IsIntact.ShouldBeFalse();
        report.BrokenAt.ShouldBe(chain[2 + brokenAfter].Position);
        report.Problem.ShouldBe(problem);
        report.Verified.ShouldBe(2);
        report.LastPosition.ShouldBe(chain[1].Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_whoever_has_the_key_can_rewrite_the_chain(bool withTheKey)
    {
        await using var audit = await NewAuditAsync();
        for (var i = 0; i < 4; i++)
        {
            await WriteAsync(audit);
        }

        // The owner changes record 1 and, to cover it up, links it and every record after it again: with a key of their
        // own, or with the application's.
        var forger = new AuditChain(withTheKey ? Key : RandomNumberGenerator.GetBytes(AuditChain.MinimumKeySize));
        var chain = await ChainAsync(audit);
        var previous = chain[0].Record.Hash!;
        foreach (var (position, record) in chain.Skip(1))
        {
            var payload = position == chain[1].Position ? """{"points":5000}""" : record.Payload;
            var forged = AuditRecord.Create(record.MessageId, record.EventType, record.OccurredAt, payload, record.ActorId, record.UserId, record.Subject);
            forger.Append(forged, previous);
            await AsOwnerPastTheTriggersAsync(
                $"UPDATE audit.records SET payload = {payload}::json, previous_hash = {forged.PreviousHash}, hash = {forged.Hash} WHERE position = {position}");
            previous = forged.Hash!;
        }

        var report = await VerifyAsync(audit);
        if (withTheKey)
        {
            // Nothing to see: this is why the key is kept away from the database and from whoever runs it.
            report.IsIntact.ShouldBeTrue();
        }
        else
        {
            report.BrokenAt.ShouldBe(chain[1].Position);
            report.Problem.ShouldBe(AuditLink.Altered);
        }
    }

    [Fact]
    public async Task Records_from_before_the_chain_are_counted_and_the_chain_starts_after_them()
    {
        await using var audit = await NewAuditAsync();

        // Written by 4.6, before records had hashes.
        await InsertUnsealedAsync(audit);
        await WriteAsync(audit);
        await WriteAsync(audit);

        var chain = await ChainAsync(audit);
        chain[1].Record.PreviousHash.ShouldBe(AuditChain.Genesis);

        var report = await VerifyAsync(audit);
        report.IsIntact.ShouldBeTrue();
        report.Unsealed.ShouldBe(1);
        report.Verified.ShouldBe(2);
    }

    [Fact]
    public async Task A_record_slipped_in_past_the_application_is_noticed()
    {
        await using var audit = await NewAuditAsync();
        await WriteAsync(audit);
        await WriteAsync(audit);

        // INSERT is allowed: the triggers refuse only changes. But a record without a hash cannot follow the chain.
        await InsertUnsealedAsync(audit);

        var report = await VerifyAsync(audit);
        report.BrokenAt.ShouldBe((await ChainAsync(audit))[^1].Position);
        report.Problem.ShouldBe(AuditLink.Unsealed);
    }

    [Fact]
    public async Task The_payload_is_kept_byte_for_byte()
    {
        await using var audit = await NewAuditAsync();

        // jsonb would give back {"points": 5, "userId": null}, and the hash, made from this text, would no longer match.
        const string payload = """{ "userId":null,   "points" : 5 }""";
        await WriteAsync(audit, payload);

        (await ChainAsync(audit)).ShouldHaveSingleItem().Record.Payload.ShouldBe(payload);
        (await VerifyAsync(audit)).IsIntact.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64")]
    [InlineData("AAECAwQFBgcICQoLDA0ODw==")]
    public async Task Without_a_usable_key_there_is_no_chain(string key)
    {
        await using var audit = await NewAuditAsync(key: key);

        // The application validates this when it starts (ValidateOnStart); here the first use does.
        Should.Throw<OptionsValidationException>(() => audit.GetRequiredService<AuditChain>());
    }

    private async Task<ServiceProvider> NewAuditAsync(int batchSize = 1000, string? key = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AuditChain:Key"] = key ?? Convert.ToBase64String(Key),
                ["AuditVerification:BatchSize"] = batchSize.ToString(CultureInfo.InvariantCulture),
            })
            .Build();

        var database = await postgres.CreateDatabaseAsync();
        _owner = database.Owner;
        return new ServiceCollection()
            .AddAuditModule(database.App, configuration)
            .BuildServiceProvider();
    }

    /// <summary>Writes one record as the consumer would: inbox row, record and link in one transaction.</summary>
    private static async Task WriteAsync(ServiceProvider audit, string payload = """{"points":5}""")
    {
        var message = new IncomingMessage(Guid.CreateVersion7(), Points, payload, DateTimeOffset.UtcNow);
        await using var scope = audit.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<InboxProcessor<AuditDbContext>>().ProcessAsync(message, Cancellation)).ShouldBeTrue();
    }

    private static async Task<List<(long Position, AuditRecord Record)>> ChainAsync(ServiceProvider audit)
    {
        await using var scope = audit.CreateAsyncScope();
        var rows = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Records
            .AsNoTracking()
            .OrderBy(record => EF.Property<long>(record, Position))
            .Select(record => new { Position = EF.Property<long>(record, Position), Record = record })
            .ToListAsync(Cancellation);
        return [.. rows.Select(row => (row.Position, row.Record))];
    }

    private static async Task<AuditChainReport> VerifyAsync(ServiceProvider audit)
    {
        await using var scope = audit.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AuditChainVerifier>().VerifyAsync(Cancellation);
    }

    private static async Task InsertUnsealedAsync(ServiceProvider audit)
    {
        await using var scope = audit.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.ExecuteSqlAsync(
            $"INSERT INTO audit.records (message_id, event_type, payload) VALUES ({Guid.CreateVersion7()}, {Points}, '{{}}')",
            Cancellation);
    }

    /// <summary>The test's connection belongs to the owner of the table, who may switch its triggers off.</summary>
    /// <summary>
    /// The owner of the table, as the test's own connection: the application role may not switch triggers off (5.6),
    /// and that is the point. What the owner does past them is what the chain must still notice.
    /// </summary>
    private async Task AsOwnerPastTheTriggersAsync(FormattableString change)
    {
        await using var owner = new ServiceCollection().AddAuditModule(_owner, new ConfigurationBuilder().Build()).BuildServiceProvider();
        await using var scope = owner.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database;
        await using var transaction = await database.BeginTransactionAsync(Cancellation);
        await database.ExecuteSqlRawAsync("ALTER TABLE audit.records DISABLE TRIGGER USER", Cancellation);
        await database.ExecuteSqlAsync(change, Cancellation);
        await database.ExecuteSqlRawAsync("ALTER TABLE audit.records ENABLE TRIGGER USER", Cancellation);
        await transaction.CommitAsync(Cancellation);
    }
}
