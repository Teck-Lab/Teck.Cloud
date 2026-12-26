using Grpc.Core;
using Teck.Cloud.Commerce.Licensing.V2;

namespace Commerce.IntegrationTests.Gateway;

/// <summary>Scripted v2 Licensing envelope outcome, including absent and trailered OK responses.</summary>
internal abstract record LicenseReply
{
    internal static LicenseReply Ok(LicenseEnvelopeFixture envelope, params string[] trailers) =>
        new Success(
            new LicenseEnvelope
            {
                Document = envelope.Document,
                KeyId = envelope.KeyId,
                Revision = envelope.Revision,
                ExpiresAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(envelope.ExpiresAt.ToUniversalTime()),
            },
            trailers);

    internal static LicenseReply Empty() => new Success(Envelope: null, Trailers: []);

    internal static LicenseReply Error(StatusCode status, params string[] trailers) => new Failed(DependencyFailure.Trailered(status, trailers));

    internal static LicenseReply Mute(StatusCode status) => new Failed(DependencyFailure.MissingTrailer(status));

    internal static LicenseReply TransportFailure() => new Failed(DependencyFailure.Transport());

    internal sealed record Success(LicenseEnvelope? Envelope, IReadOnlyList<string> Trailers) : LicenseReply;

    internal sealed record Failed(DependencyFailure Failure) : LicenseReply;
}
