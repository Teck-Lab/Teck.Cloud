using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Discovers actual Kestrel addresses after startup.</summary>
internal static class BoundLoopback
{
    internal static Uri Read(WebApplication application, string scheme)
    {
        var addresses = ObservedAddresses(application);
        var prefix = scheme + ":";
        var matching = addresses.Where(value => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matching.Length == 1 && Uri.TryCreate(matching[0], UriKind.Absolute, out var address) && IsLoopback(address, scheme)
            ? address
            : throw new InvalidOperationException(
                $"Expected exactly one bound {scheme} address on 127.0.0.1 with a nonzero port; observed: [{string.Join(", ", addresses)}].");
    }

    internal static ICollection<string> ObservedAddresses(WebApplication application) =>
        application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses
        ?? Array.Empty<string>();

    internal static bool IsLoopback(Uri address, string scheme) =>
        address.IsAbsoluteUri
        && string.Equals(address.Scheme, scheme, StringComparison.OrdinalIgnoreCase)
        && address.OriginalString.StartsWith(scheme + "://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
        && string.Equals(address.Host, "127.0.0.1", StringComparison.Ordinal)
        && address.Port > 0;
}
