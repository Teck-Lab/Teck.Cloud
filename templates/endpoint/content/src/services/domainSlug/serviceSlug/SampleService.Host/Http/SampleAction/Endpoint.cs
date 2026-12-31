using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Wolverine;

namespace Teck.Cloud.SampleDomain.SampleService.Host.Http.SampleAction;

/// <summary>Executes SampleAction for an authorized tenant.</summary>
/// <param name="bus">The application bus.</param>
/// <param name="operation">The validated operation context.</param>
public sealed class SampleActionEndpoint(IMessageBus bus, OperationContext operation)
    : Endpoint<SampleActionRequest, SampleActionResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ReleaseNumber);
#if (method == "GET")
        Get("/{version}/serviceSlug/actionSlug/{id:guid}");
        RequestBinder(new RequestBinder<SampleActionRequest>(BindingSource.RouteValues));
#elif (method == "POST")
        Post("/{version}/serviceSlug/actionSlug");
#elif (method == "PUT")
        Put("/{version}/serviceSlug/actionSlug");
#elif (method == "PATCH")
        Patch("/{version}/serviceSlug/actionSlug");
#else
        Delete("/{version}/serviceSlug/actionSlug/{id:guid}");
        RequestBinder(new RequestBinder<SampleActionRequest>(BindingSource.RouteValues));
#endif
        Options(builder => builder
            .RequireProtectedResource("resourcePlaceholder", "scopePlaceholder")
            .WithMetadata(OperationScope.Tenant)
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(SampleActionRequest req, CancellationToken ct)
    {
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<Guid>>(
            tenant, SampleActionMapper.ToMessage(req, tenant), ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(result.ToProblemResult()).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(SampleActionMapper.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
