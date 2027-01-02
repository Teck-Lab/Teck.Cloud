using FastEndpoints;
using SharedKernel.Infrastructure.Hosting;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

internal sealed class AdminCommerceGroup : Group
{
    public AdminCommerceGroup()
    {
        Configure("{version}" + CommercePaths.Admin, static endpoint => endpoint.Tags(ApiAudience.Admin));
    }
}
