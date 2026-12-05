using System.Text.Json;
using MemoryPack;
using NSubstitute;
using SharedKernel.Infrastructure.Messaging;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Xunit;

namespace SharedKernel.Infrastructure.UnitTests;

/// <summary>Proves MemoryPack is the foundation default while the frozen v1 commerce events stay JSON.</summary>
public sealed class MessagingSerializationTests
{
    private const string ConnectionString = "Host=localhost;Port=5432;Database=foundation_tests;Username=foundation;Password=foundation";
    private const string Schema = "test_messaging";

    private static readonly string[] LicenseDesiredFieldNames =
        ["messageId", "occurredAt", "tenantId", "orderId", "subscriptionId", "revision", "enabled", "tier", "addOnCodes", "notAfter"];

    private static readonly string[] LicenseStateFieldNames =
        ["messageId", "occurredAt", "tenantId", "orderId", "subscriptionId", "revision", "desiredRevision", "state", "licenseRevision", "keyId", "expiresAt"];

    /// <summary>The foundation registration installs MemoryPack as the default serializer.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task UseFoundationMessagingInstallsMemoryPackAsDefaultSerializer()
    {
        await using var options = CreateFoundationOptions();

        options.DefaultSerializer.ContentType.ShouldBe("binary/memorypack");
        options.DefaultSerializer.ShouldNotBeOfType<SystemTextJsonSerializer>();

        var probe = new MemoryPackProbeMessage { Id = Guid.NewGuid(), Name = "memorypack-round-trip" };
        var payload = options.DefaultSerializer.WriteMessage(probe);
        var replay = MemoryPackSerializer.Deserialize<MemoryPackProbeMessage>(payload);
        _ = replay.ShouldNotBeNull();
        replay.Id.ShouldBe(probe.Id);
        replay.Name.ShouldBe(probe.Name);
    }

    /// <summary>Inbound application/json envelopes still resolve System.Text.Json after the default switches.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task UseFoundationMessagingKeepsJsonRegisteredForInboundV1Envelopes()
    {
        await using var options = CreateFoundationOptions();

        var serializer = options.DetermineSerializer(new Envelope { ContentType = "application/json" });

        _ = serializer.ShouldBeOfType<SystemTextJsonSerializer>();
        serializer.ContentType.ShouldBe("application/json");
    }

    /// <summary>The orders-to-licensing v1 event keeps its exact JSON names, nullability and message identity.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task RouteJsonIntegrationEventKeepsLicenseDesiredPayloadJson()
    {
        await using var options = CreateFoundationOptions();
        options.RouteJsonIntegrationEvent<LicenseDesiredEvent>(CommerceMessaging.LicenseDesired);
        var serializer = CompileExchangeSerializer(options, CommerceMessaging.LicenseDesired);

        var message = new LicenseDesiredEvent(
            MessageId: Guid.NewGuid(),
            OccurredAt: new DateTimeOffset(2026, 12, 5, 10, 11, 12, 345, TimeSpan.FromHours(2)),
            TenantId: Guid.NewGuid(),
            OrderId: Guid.NewGuid(),
            SubscriptionId: Guid.NewGuid(),
            Revision: 7,
            Enabled: true,
            Tier: CommerceMessaging.DedicatedTier,
            AddOnCodes: ["audit", "backup"],
            NotAfter: null);

        var payload = serializer.Write(new Envelope(message));
        using var document = JsonDocument.Parse(payload);
        var names = document.RootElement.EnumerateObject().Select(static property => property.Name).ToArray();
        names.Order(StringComparer.Ordinal).ShouldBe(LicenseDesiredFieldNames.Order(StringComparer.Ordinal));
        document.RootElement.GetProperty("messageId").GetGuid().ShouldBe(message.MessageId);
        document.RootElement.GetProperty("notAfter").ValueKind.ShouldBe(JsonValueKind.Null);

        var replay = serializer.ReadFromData(typeof(LicenseDesiredEvent), new Envelope { Data = payload });
        var decoded = replay.ShouldBeOfType<LicenseDesiredEvent>();
        decoded.MessageId.ShouldBe(message.MessageId);
        decoded.OccurredAt.ShouldBe(message.OccurredAt);
        decoded.OccurredAt.Offset.ShouldBe(message.OccurredAt.Offset);
        decoded.TenantId.ShouldBe(message.TenantId);
        decoded.OrderId.ShouldBe(message.OrderId);
        decoded.SubscriptionId.ShouldBe(message.SubscriptionId);
        decoded.Revision.ShouldBe(message.Revision);
        decoded.Enabled.ShouldBe(message.Enabled);
        decoded.Tier.ShouldBe(message.Tier);
        decoded.AddOnCodes.ShouldBe(message.AddOnCodes);
        decoded.NotAfter.ShouldBeNull();
    }

    /// <summary>The licensing-to-orders v1 event keeps its exact JSON names, nullability and message identity.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task RouteJsonIntegrationEventKeepsLicenseStatePayloadJson()
    {
        await using var options = CreateFoundationOptions();
        options.RouteJsonIntegrationEvent<LicenseStateEvent>(CommerceMessaging.LicenseState);
        var serializer = CompileExchangeSerializer(options, CommerceMessaging.LicenseState);

        var message = new LicenseStateEvent(
            MessageId: Guid.NewGuid(),
            OccurredAt: new DateTimeOffset(2026, 12, 5, 8, 9, 10, 111, TimeSpan.Zero),
            TenantId: Guid.NewGuid(),
            OrderId: Guid.NewGuid(),
            SubscriptionId: Guid.NewGuid(),
            Revision: 7,
            DesiredRevision: 7,
            State: CommerceMessaging.InactiveState,
            LicenseRevision: null,
            KeyId: null,
            ExpiresAt: null);

        var payload = serializer.Write(new Envelope(message));
        using var document = JsonDocument.Parse(payload);
        var names = document.RootElement.EnumerateObject().Select(static property => property.Name).ToArray();
        names.Order(StringComparer.Ordinal).ShouldBe(LicenseStateFieldNames.Order(StringComparer.Ordinal));
        document.RootElement.GetProperty("messageId").GetGuid().ShouldBe(message.MessageId);
        document.RootElement.GetProperty("state").GetString().ShouldBe(CommerceMessaging.InactiveState);
        document.RootElement.GetProperty("licenseRevision").ValueKind.ShouldBe(JsonValueKind.Null);
        document.RootElement.GetProperty("keyId").ValueKind.ShouldBe(JsonValueKind.Null);
        document.RootElement.GetProperty("expiresAt").ValueKind.ShouldBe(JsonValueKind.Null);

        var replay = serializer.ReadFromData(typeof(LicenseStateEvent), new Envelope { Data = payload });
        var decoded = replay.ShouldBeOfType<LicenseStateEvent>();
        decoded.MessageId.ShouldBe(message.MessageId);
        decoded.OccurredAt.ShouldBe(message.OccurredAt);
        decoded.OccurredAt.Offset.ShouldBe(message.OccurredAt.Offset);
        decoded.TenantId.ShouldBe(message.TenantId);
        decoded.OrderId.ShouldBe(message.OrderId);
        decoded.SubscriptionId.ShouldBe(message.SubscriptionId);
        decoded.Revision.ShouldBe(message.Revision);
        decoded.DesiredRevision.ShouldBe(message.DesiredRevision);
        decoded.State.ShouldBe(message.State);
        decoded.LicenseRevision.ShouldBeNull();
        decoded.KeyId.ShouldBeNull();
        decoded.ExpiresAt.ShouldBeNull();
    }

    private static WolverineOptions CreateFoundationOptions()
    {
        var options = new WolverineOptions();
        options.UseFoundationMessaging<MessagingProbeWriteDbContext>(ConnectionString, Schema);
        return options;
    }

    private static IMessageSerializer CompileExchangeSerializer(WolverineOptions options, string exchange)
    {
        var endpoint = options.Transports.TryGetEndpoint(new Uri($"rabbitmq://exchange/{exchange}", UriKind.Absolute)).ShouldNotBeNull();
        var runtime = Substitute.For<IWolverineRuntime>();
        _ = runtime.Options.Returns(options);
        _ = runtime.DurabilitySettings.Returns(options.Durability);
        endpoint.Compile(runtime);

        var serializer = endpoint.DefaultSerializer.ShouldNotBeNull();
        serializer.ContentType.ShouldBe("application/json");
        _ = serializer.ShouldBeOfType<SystemTextJsonSerializer>();
        options.DefaultSerializer.ContentType.ShouldBe("binary/memorypack");
        return serializer;
    }
}
