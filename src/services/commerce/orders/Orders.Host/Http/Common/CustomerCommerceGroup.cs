using FastEndpoints;
using SharedKernel.Infrastructure.Hosting;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

internal sealed class CustomerCommerceGroup : Group
{
    public CustomerCommerceGroup()
    {
        Configure("{version}" + CommercePaths.Customer, static endpoint => endpoint.Tags(ApiAudience.Customer));
    }
}
