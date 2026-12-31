using FastEndpoints;
using SharedKernel.Infrastructure.MultiTenancy;

namespace SharedKernel.Api.TestHost;

/// <summary>Confirms unmarked endpoints keep their previous response behavior.</summary>
public sealed class UnlistedProblemProbeEndpoint : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("/unlisted-problem-probe");
        AllowAnonymous();
        Options(builder => builder.WithMetadata(OperationScope.Global));
    }

    /// <inheritdoc/>
    public override Task HandleAsync(CancellationToken ct)
    {
        HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
        return Send.ResultAsync(Results.StatusCode(StatusCodes.Status401Unauthorized));
    }
}
