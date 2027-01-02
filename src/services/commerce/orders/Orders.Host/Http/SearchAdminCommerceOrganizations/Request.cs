using FastEndpoints;

namespace Teck.Cloud.Commerce.Orders.Host.Http.SearchAdminCommerceOrganizations;

/// <summary>Query inputs for the bounded authorized organization-name search.</summary>
public sealed class SearchOrganizationsRequest
{
    /// <summary>Gets or sets the required display-name substring.</summary>
    [QueryParam]
    public string? Name { get; set; }

    /// <summary>Gets or sets the maximum number of organizations to return, from 1 through 100.</summary>
    [QueryParam]
    [System.ComponentModel.DefaultValue(25U)]
    public uint? Limit { get; set; } = 25;

    /// <summary>Gets or sets the opaque continuation cursor.</summary>
    [QueryParam]
    public string? Cursor { get; set; }
}
