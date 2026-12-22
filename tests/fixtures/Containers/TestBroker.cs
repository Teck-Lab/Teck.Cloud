using Testcontainers.RabbitMq;

namespace Integration.Containers;

/// <summary>Expose the broker startup message on stdout for Testcontainers' readiness check.</summary>
internal static class TestBroker
{
    internal static RabbitMqBuilder CreateBuilder() =>
        new RabbitMqBuilder("dhi.io/rabbitmq:4.4.2@sha256:21134c1bdef2438223405f5d88ec6ee01b8bca8691d8a0ef106768fe2bd77db5")
            .WithEnvironment("RABBITMQ_LOGS", "-");
}
