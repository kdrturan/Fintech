namespace Banking.Messaging.RabbitMq;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public const string ConnectionStringName = "RabbitMq";

    /// <summary>From <c>ConnectionStrings:RabbitMq</c>, an <c>amqp://</c> URI. It holds a password: never in the repository outside development.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>The topic exchange every module publishes to. Routing keys are the event types.</summary>
    public string Exchange { get; set; } = "banking.events";
}
