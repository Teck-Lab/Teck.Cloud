namespace Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;

/// <summary>Shared bounded deadline for one staff discovery request, including tenant resolution.</summary>
public static class StaffDiscoveryLimits
{
    /// <summary>The total time budget shared by discovery directory and read work.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
}
