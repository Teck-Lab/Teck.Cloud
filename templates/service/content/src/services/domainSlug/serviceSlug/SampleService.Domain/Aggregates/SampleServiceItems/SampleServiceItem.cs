using SharedKernel.Core.Domain;

namespace Teck.Cloud.SampleDomain.SampleService.Domain.Aggregates.SampleServiceItems;

/// <summary>A tenant-owned SampleService item.</summary>
public sealed class SampleServiceItem : BaseEntity, IAggregateRoot, ITenantScoped
{
    private SampleServiceItem()
    {
    }

    /// <inheritdoc/>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Creates an item for an established tenant.</summary>
    /// <param name="tenantId">The validated operation tenant.</param>
    /// <returns>The new item.</returns>
    public static SampleServiceItem Create(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new SampleServiceItem { TenantId = tenantId };
    }
}
