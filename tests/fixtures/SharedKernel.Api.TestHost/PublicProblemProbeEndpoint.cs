using FastEndpoints;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;

namespace SharedKernel.Api.TestHost;

/// <summary>Exercises the opt-in shared public problem pipeline on a real endpoint.</summary>
/// <param name="state">The probe synchronization state supplied by the fixture host.</param>
public sealed class PublicProblemProbeEndpoint(PublicProblemProbeState state) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("/public-problem-probe");
        AllowAnonymous();
        Options(builder => builder
            .WithMetadata(OperationScope.Global)
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        switch (Query<string>("mode", isRequired: false))
        {
            case "dependency":
                throw new PublicProblemDependencyException("fixture-dependency-private-marker");
            case "unexpected":
                throw new InvalidOperationException("fixture-unexpected-private-marker");
            case "payload-too-large":
                throw new BadHttpRequestException("fixture-too-large-private-marker", StatusCodes.Status413PayloadTooLarge);
            case "malformed":
                throw new BadHttpRequestException("fixture-malformed-private-marker", StatusCodes.Status400BadRequest);
            case "cancel":
                state.RecordEntered();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
                finally
                {
                    state.RecordCompleted();
                }

                return;
            case "auth-401-empty":
                HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
                _ = await Send.ResultAsync(Results.StatusCode(StatusCodes.Status401Unauthorized)).ConfigureAwait(false);
                return;
            case "auth-403-empty":
                _ = await Send.ResultAsync(Results.StatusCode(StatusCodes.Status403Forbidden)).ConfigureAwait(false);
                return;
            case "auth-401-written":
                HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                HttpContext.Response.ContentType = "application/json";
                await HttpContext.Response.WriteAsync("{\"existing\":true}", ct).ConfigureAwait(false);
                return;
            default:
                HttpContext.Response.StatusCode = StatusCodes.Status200OK;
                await HttpContext.Response.WriteAsync("ok", ct).ConfigureAwait(false);
                return;
        }
    }
}
