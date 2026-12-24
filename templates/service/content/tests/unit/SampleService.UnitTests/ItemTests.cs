using Shouldly;
using Teck.Cloud.SampleDomain.SampleService.Domain.Aggregates.SampleServiceItems;
using Xunit;

namespace SampleService.UnitTests;

/// <summary>Checks tenant ownership at creation.</summary>
public sealed class ItemTests
{
    /// <summary>Rejects missing ownership and assigns a distinct identity to each new item.</summary>
    [Fact]
    public void CreationRequiresTenant()
    {
        _ = Should.Throw<ArgumentException>(() => SampleServiceItem.Create(" "));
        var item = SampleServiceItem.Create("tenant-a");
        item.TenantId.ShouldBe("tenant-a");
        item.Id.ShouldNotBe(SampleServiceItem.Create("tenant-a").Id);
    }
}
