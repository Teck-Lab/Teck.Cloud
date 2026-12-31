using ErrorOr;
using SharedKernel.Core.Database;
#if (model == "")
using Teck.Cloud.SampleDomain.SampleService.Application.Items.ReadModels;
#endif
using Wolverine.Attributes;

namespace Teck.Cloud.SampleDomain.SampleService.Application.SampleCapability.Features.SampleAction.VReleaseNumber;

/// <summary>Handles SampleAction in the established tenant scope.</summary>
[NonTransactional]
public static class SampleActionQueryHandler
{
    /// <summary>Rejects the operation until its domain rules and ownership checks are implemented.</summary>
    /// <param name="message">Validated request.</param>
    /// <param name="repository">Tenant-scoped read repository.</param>
    /// <returns>The application result.</returns>
    public static ErrorOr<Guid> Handle(
        SampleActionQuery message,
#if (model == "")
        IGenericReadRepository<SampleServiceItemReadModel, Guid> repository)
#else
        IGenericReadRepository<ExplicitModel, Guid> repository)
#endif
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(repository);
        return Error.Failure("SampleAction.Unimplemented");
    }
}
