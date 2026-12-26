using Riok.Mapperly.Abstractions;
using Teck.Cloud.SampleDomain.SampleService.Application.SampleCapability.Features.SampleAction.VReleaseNumber;

namespace Teck.Cloud.SampleDomain.SampleService.Host.Http.SampleAction;

[Mapper]
internal static partial class SampleActionMapper
{
#if (method == "GET")
    internal static partial SampleActionQuery ToMessage(SampleActionRequest request, string tenantId);
#else
    internal static partial SampleActionCommand ToMessage(SampleActionRequest request, string tenantId);
#endif

    internal static SampleActionResponse ToResponse(Guid id) => new(id);
}
