using SharedKernel.Core.Database;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using LicensingHostApi = Teck.Cloud.Commerce.Licensing.Host.LicensingHost;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

namespace Licensing.IntegrationTests;

/// <summary>The approved Licensing static startup verification inputs and test-only negative-control selection.</summary>
internal static class LicensingStaticCase
{
    internal const string HostName = "Licensing";
    internal const string SiblingName = "Orders";
    internal const string SiblingGeneratedRelativePath = "src/services/commerce/orders/Orders.Host/Internal/Generated";
    internal const string CaseVariable = "COMMERCE_STATIC_NEGATIVE_CASE";
    internal const string HostVariable = "COMMERCE_STATIC_NEGATIVE_HOST";
    internal const string RootVariable = "TECK_COMMERCE_STATIC_ROOT";
    internal const string PristineRootVariable = "TECK_COMMERCE_STATIC_PRISTINE_ROOT";
    internal const string RegistryKind = "registry";
    internal const string AdapterKind = "adapter";
    internal const string RegistryGuardPrefix = "Commerce static Wolverine registry invalid:";
    internal const string RegistryLogPrefix = "Using pre-generated Wolverine HandlerRegistry (";
    internal const string RegistryFallbackMessage = "no pre-generated HandlerRegistry";

    internal static readonly CommerceStaticHost Host = new(
        HostName,
        "src/services/commerce/licensing/Licensing.Host/Internal/Generated",
        "GetCurrentLicenseHandler",
        typeof(LicensingHostApi),
        [
            typeof(OperationContext),
            typeof(ITenantDirectory),
            typeof(OrdersV2.Orders.OrdersClient),
            typeof(LicensingReadDbContext),
            typeof(LicensingWriteDbContext),
            typeof(IUnitOfWork),
        ]);

    /// <summary>Reads the hosting profile used by the disposable Commerce stack.</summary>
    /// <returns>The Testing environment required by standalone Redis and isolated loopback listeners.</returns>
    internal static string ExpectedProfile() => CommerceTestConfiguration.HostEnvironment;

    /// <summary>Reads the explicit test-only negative-control selection for the Licensing host; null means the positive run.</summary>
    /// <returns>The selected corruption case, host and source roots.</returns>
    /// <exception cref="InvalidOperationException">The selection is incomplete, not approved or names another app.</exception>
    internal static NegativeSelection? ReadNegative()
    {
        var kind = TrimmedEnvironment(CaseVariable);
        if (kind is null)
        {
            return null;
        }

        if (!string.Equals(kind, RegistryKind, StringComparison.Ordinal)
            && !string.Equals(kind, AdapterKind, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                CaseVariable + " must be '" + RegistryKind + "', '" + AdapterKind + "' or unset; observed '" + kind + "'.");
        }

        var host = TrimmedEnvironment(HostVariable)
            ?? throw new InvalidOperationException(HostVariable + " is required when " + CaseVariable + " is set.");
        return string.Equals(host, HostName, StringComparison.Ordinal)
            ? new NegativeSelection(kind, Host, AbsoluteRoot(RootVariable), AbsoluteRoot(PristineRootVariable))
            : throw new InvalidOperationException(
                HostVariable + " must be '" + HostName + "' for the Licensing suite; observed '" + host + "'.");
    }

    private static string? TrimmedEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string AbsoluteRoot(string name)
    {
        var value = TrimmedEnvironment(name)
            ?? throw new InvalidOperationException(name + " is required for the test-only negative-control run.");
        return Path.IsPathRooted(value) ? value : throw new InvalidOperationException(name + " must be an absolute path; observed '" + value + "'.");
    }
}
