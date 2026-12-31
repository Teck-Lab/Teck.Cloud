using ErrorOr;
using SharedKernel.Core.CQRS;
using SharedKernel.Core.MultiTenancy;

namespace Teck.Cloud.SampleDomain.SampleService.Application.SampleCapability.Features.SampleAction.VReleaseNumber;

/// <summary>Requests SampleAction in the authenticated tenant.</summary>
/// <param name="TenantId">Validated operation tenant.</param>
/// <param name="Id">Requested item identifier.</param>
public sealed record SampleActionQuery(string TenantId, Guid Id) : IQuery<ErrorOr<Guid>>, ITenantMessage;
