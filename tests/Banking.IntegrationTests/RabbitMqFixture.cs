using Testcontainers.RabbitMq;

[assembly: AssemblyFixture(typeof(Banking.IntegrationTests.RabbitMqFixture))]

namespace Banking.IntegrationTests;

/// <summary>
/// One disposable RabbitMQ broker shared by every test in the assembly. Test classes stay apart by publishing to an
/// exchange of their own (<see cref="BankingApiFactory.Exchange"/>), as they stay apart in PostgreSQL by a database of their own.
/// </summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4-alpine")
        .WithUsername("banking")
        .WithPassword(Guid.NewGuid().ToString("N"))
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
