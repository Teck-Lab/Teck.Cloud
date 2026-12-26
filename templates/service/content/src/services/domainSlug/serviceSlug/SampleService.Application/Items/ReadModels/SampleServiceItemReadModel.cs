using SharedKernel.Core.Domain;

namespace Teck.Cloud.SampleDomain.SampleService.Application.Items.ReadModels;

/// <summary>Tenant-scoped view of a SampleService item.</summary>
public sealed class SampleServiceItemReadModel : ReadModelBase<Guid>, ITenantScoped
{
    /// <inheritdoc/>
    public string TenantId { get; set; } = string.Empty;
}
