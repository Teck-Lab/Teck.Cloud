using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Teck.Cloud.Commerce.Licensing.Domain.Aggregates.LicenseGrants;

namespace Teck.Cloud.Commerce.Licensing.Infrastructure.Database.Configurations;

internal sealed class LicenseGrantStateConverter() : ValueConverter<LicenseGrantState, string>(
    state => ToStoredState(state),
    value => FromStoredState(value))
{
    private static string ToStoredState(LicenseGrantState state) => state switch
    {
        LicenseGrantState.Active => "active",
        LicenseGrantState.Inactive => "inactive",
        LicenseGrantState.Superseded => "superseded",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static LicenseGrantState FromStoredState(string value) => value switch
    {
        "active" => LicenseGrantState.Active,
        "inactive" => LicenseGrantState.Inactive,
        "superseded" => LicenseGrantState.Superseded,
        _ => throw new InvalidOperationException("Unrecognized stored license grant state."),
    };
}
