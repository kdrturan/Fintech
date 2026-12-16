using Banking.Web.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Banking.UnitTests;

public sealed class LocalCredentialsTests
{
    [Theory]
    [InlineData("Host=localhost;Port=5432;Database=banking;Username=banking_app;Password=banking_app")]
    [InlineData("Host=db;User ID=banking_app;password=BANKING_APP")]
    [InlineData("amqp://banking:banking@localhost:5672/")]
    [InlineData("amqps://guest:guest@broker/bank")]
    public void A_developers_password_stops_the_application_outside_development(string connectionString)
    {
        var failure = Should.Throw<InvalidOperationException>(() => Start(Environments.Production, connectionString));

        // Names the setting to change, and repeats nothing of it.
        failure.Message.ShouldContain("ConnectionStrings:Some");
        failure.Message.ShouldNotContain(connectionString);

        Should.NotThrow(() => Start(Environments.Development, connectionString));
    }

    [Theory]
    [InlineData("Host=db;Username=banking_app;Password=4f1c9a")]
    [InlineData("Host=db;Username=banking_app")] // A certificate, or a password file.
    [InlineData("amqp://banking:4f1c9a@broker:5672/")]
    [InlineData("amqp://broker:5672/")]
    [InlineData("valkey:6379")]
    [InlineData("")]
    public void Anything_else_is_the_operators_business(string connectionString) =>
        Should.NotThrow(() => Start(Environments.Production, connectionString));

    private static void Start(string environment, string connectionString)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
        builder.Configuration.AddInMemoryCollection([new("ConnectionStrings:Some", connectionString)]);
        builder.RefuseLocalCredentials();
    }
}
