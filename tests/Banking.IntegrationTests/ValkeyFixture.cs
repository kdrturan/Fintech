using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(Banking.IntegrationTests.ValkeyFixture))]

namespace Banking.IntegrationTests;

/// <summary>
/// One disposable Valkey shared by every test in the assembly; the Redis module of Testcontainers starts it, since Valkey
/// speaks the same protocol. Test classes stay apart by a key prefix of their own (<see cref="BankingApiFactory"/>).
/// </summary>
public sealed class ValkeyFixture : IAsyncLifetime
{
    private readonly RedisContainer _container = new RedisBuilder("valkey/valkey:9-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
