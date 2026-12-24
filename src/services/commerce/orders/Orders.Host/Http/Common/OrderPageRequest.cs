using FastEndpoints;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Paging inputs shared by the customer and staff order lists.</summary>
public sealed class OrderPageRequest
{
    /// <summary>Gets or sets the maximum number of orders to return, from 1 through 100.</summary>
    [QueryParam]
    [System.ComponentModel.DefaultValue(25U)]
    public uint? Limit { get; set; } = 25;

    /// <summary>Gets or sets the opaque continuation token for the current scope.</summary>
    [QueryParam]
    public string? Cursor { get; set; }
}
