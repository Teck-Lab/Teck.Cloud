using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Exercises the published commerce.license-state.v1 grammar at the Orders consumer validator.</summary>
public sealed class LicenseStateEventValidatorTests
{
    private readonly LicenseStateEventValidator _validator = new();

    /// <summary>Contract-valid active and inactive forms are accepted, including the documented key width.</summary>
    [Fact]
    public void AcceptsContractValidActiveAndInactiveForms()
    {
        var active = Active(new string('k', 64));
        _validator.Validate(active).IsValid.ShouldBeTrue();

        var inactive = active with
        {
            State = CommerceMessaging.InactiveState,
            LicenseRevision = null,
            KeyId = null,
            ExpiresAt = null,
        };
        _validator.Validate(inactive).IsValid.ShouldBeTrue();
    }

    /// <summary>State, revision and active-only grammar violations are rejected.</summary>
    [Fact]
    public void RejectsMalformedStateRevisionAndActiveOnlyFields()
    {
        var active = Active("K1");
        var inactive = active with
        {
            State = CommerceMessaging.InactiveState,
            LicenseRevision = null,
            KeyId = null,
            ExpiresAt = null,
        };

        var invalid = new[]
        {
            active with { Revision = 0 },
            active with { DesiredRevision = 0 },
            active with { DesiredRevision = active.Revision + 1 },
            active with { State = "unknown" },
            active with { LicenseRevision = 0 },
            active with { LicenseRevision = null },
            active with { KeyId = null },
            active with { KeyId = string.Empty },
            active with { KeyId = new string('k', 65) },
            active with { ExpiresAt = null },
            inactive with { LicenseRevision = 1 },
            inactive with { KeyId = "K1" },
            inactive with { ExpiresAt = DateTimeOffset.UtcNow },
        };

        foreach (var message in invalid)
        {
            _validator.Validate(message).IsValid.ShouldBeFalse(message.ToString());
        }
    }

    private static LicenseStateEvent Active(string keyId) => new(
        Guid.NewGuid(),
        DateTimeOffset.UtcNow,
        new Guid(0x3f0f0f6e, 0x6b1a, 0x4d1e, 0x9f, 0x4a, 0x1c, 0x2b, 0x3d, 0x4e, 0x5f, 0x60),
        new Guid(0x2b3c4d5e, 0x6f70, 0x4a1b, 0x9c, 0x2d, 0x3e, 0x4f, 0x50, 0x61, 0x72, 0x83),
        new Guid(0x4c5d6e7f, 0x8091, 0x4b2c, 0x8d, 0x3e, 0x4f, 0x50, 0x61, 0x72, 0x83, 0x94),
        7,
        7,
        CommerceMessaging.ActiveState,
        1,
        keyId,
        DateTimeOffset.UtcNow.AddMinutes(10));
}
