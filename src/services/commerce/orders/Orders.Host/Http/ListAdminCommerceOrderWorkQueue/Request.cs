using FastEndpoints;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ListAdminCommerceOrderWorkQueue;

/// <summary>Query inputs for the bounded authorized order work queue.</summary>
public sealed class WorkQueuePageRequest
{
    /// <summary>Gets or sets the optional canonical queue status filter.</summary>
    [QueryParam]
    public string? Status { get; set; }

    /// <summary>Gets or sets the optional inclusive minimum elapsed whole hours.</summary>
    [QueryParam]
    public int? MinAgeHours { get; set; }

    /// <summary>Gets or sets the optional inclusive maximum elapsed whole hours.</summary>
    [QueryParam]
    public int? MaxAgeHours { get; set; }

    /// <summary>Gets or sets the maximum number of rows to return, from 1 through 100.</summary>
    [QueryParam]
    [System.ComponentModel.DefaultValue(25U)]
    public uint? Limit { get; set; } = 25;

    /// <summary>Gets or sets the opaque continuation cursor.</summary>
    [QueryParam]
    public string? Cursor { get; set; }
}
