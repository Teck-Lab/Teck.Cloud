using ErrorOr;
using SharedKernel.Core.Database;
#if (model == "")
using Teck.Cloud.SampleDomain.SampleService.Domain.Aggregates.SampleServiceItems;
#endif

namespace Teck.Cloud.SampleDomain.SampleService.Application.SampleCapability.Features.SampleAction.VReleaseNumber;

/// <summary>Handles SampleAction in the established tenant scope.</summary>
public static class SampleActionCommandHandler
{
    /// <summary>Rejects the operation until its domain rules and ownership checks are implemented.</summary>
    /// <param name="message">Validated request.</param>
    /// <param name="repository">Tenant-scoped write repository.</param>
    /// <returns>The application result.</returns>
    public static ErrorOr<Guid> Handle(
        SampleActionCommand message,
#if (model == "")
        IGenericWriteRepository<SampleServiceItem, Guid> repository)
#else
        IGenericWriteRepository<ExplicitModel, Guid> repository)
#endif
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(repository);
        return Error.Failure("SampleAction.Unimplemented");
    }
}
