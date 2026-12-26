using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharedKernel.Persistence.Database;
using Teck.Cloud.SampleDomain.SampleService.Domain.Aggregates.SampleServiceItems;

namespace Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database.Configurations.Write;

/// <summary>Maps the write side of SampleService items.</summary>
public sealed class SampleServiceItemConfiguration : IWriteModelConfiguration<SampleServiceItem>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<SampleServiceItem> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.ToTable("items", "serviceSlug");
        _ = builder.HasKey(item => item.Id);
    }
}
