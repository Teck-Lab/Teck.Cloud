using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharedKernel.Persistence.Database;
using Teck.Cloud.SampleDomain.SampleService.Application.Items.ReadModels;

namespace Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database.Configurations.Read;

/// <summary>Maps the read side of SampleService items.</summary>
public sealed class SampleServiceItemReadModelConfiguration : IReadModelConfiguration<SampleServiceItemReadModel>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<SampleServiceItemReadModel> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _ = builder.ToTable("items", "serviceSlug", table => table.ExcludeFromMigrations());
        _ = builder.HasKey(item => item.Id);
    }
}
