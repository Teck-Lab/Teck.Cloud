using System.Text;
using FastEndpoints;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ReceiveStripeWebhook;

/// <summary>Receives the signed provider payload without model binding or reserialization.</summary>
/// <param name="intake">Verifies the original body and signature before accepting a delivery.</param>
public sealed class ReceiveStripeWebhookEndpoint(StripeWebhookIntake intake) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Post("/internal/billing/stripe/{version}/webhook");
        AllowAnonymous();
        Options(builder => builder.WithMetadata(OperationScope.Global).ExcludeFromDescription());
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        using var reader = new StreamReader(HttpContext.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        var signature = HttpContext.Request.Headers["Stripe-Signature"].ToString();
        var outcome = await intake.HandleAsync(body, signature, ct).ConfigureAwait(false);
        _ = await Send.ResultAsync(outcome == WebhookIntakeOutcome.InvalidSignature ? Results.BadRequest() : Results.Ok()).ConfigureAwait(false);
    }
}
