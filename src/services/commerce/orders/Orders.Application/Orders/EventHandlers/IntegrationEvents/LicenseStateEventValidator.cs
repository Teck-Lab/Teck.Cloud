using FluentValidation;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.EventHandlers.IntegrationEvents;

/// <summary>Validates the published commerce.license-state.v1 event grammar before consumer work.</summary>
public sealed class LicenseStateEventValidator : AbstractValidator<LicenseStateEvent>
{
    private const int MaximumKeyIdLength = 64;

    /// <summary>Initializes a new instance of the <see cref="LicenseStateEventValidator"/> class.</summary>
    public LicenseStateEventValidator()
    {
        _ = RuleFor(message => message.Revision).GreaterThan(0U);
        _ = RuleFor(message => message.DesiredRevision).GreaterThan(0U);
        _ = RuleFor(message => message.DesiredRevision).Must((message, desired) => desired == message.Revision);
        _ = RuleFor(message => message.State).Must(state =>
            string.Equals(state, CommerceMessaging.ActiveState, StringComparison.Ordinal)
            || string.Equals(state, CommerceMessaging.InactiveState, StringComparison.Ordinal));

        _ = When(message => string.Equals(message.State, CommerceMessaging.ActiveState, StringComparison.Ordinal), () =>
        {
            _ = RuleFor(message => message.LicenseRevision).NotNull().GreaterThan(0U);
            _ = RuleFor(message => message.KeyId).NotNull().Must(keyId => keyId is { Length: >= 1 and <= MaximumKeyIdLength });
            _ = RuleFor(message => message.ExpiresAt).NotNull();
        });

        _ = When(message => string.Equals(message.State, CommerceMessaging.InactiveState, StringComparison.Ordinal), () =>
        {
            _ = RuleFor(message => message.LicenseRevision).Null();
            _ = RuleFor(message => message.KeyId).Null();
            _ = RuleFor(message => message.ExpiresAt).Null();
        });
    }
}
