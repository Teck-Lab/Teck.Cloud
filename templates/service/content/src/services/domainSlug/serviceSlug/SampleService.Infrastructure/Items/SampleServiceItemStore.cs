using Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;

namespace Teck.Cloud.SampleDomain.SampleService.Infrastructure.Items;

/// <summary>Read-store helper composed through generated service registrations.</summary>
/// <param name="context">The scoped read context.</param>
public sealed class SampleServiceItemStore(SampleServiceReadDbContext context)
{
    /// <summary>Gets the read context used by this store.</summary>
    public SampleServiceReadDbContext Context { get; } = context ?? throw new ArgumentNullException(nameof(context));
}
