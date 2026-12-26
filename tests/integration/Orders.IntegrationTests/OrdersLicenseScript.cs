using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.V2;

namespace Orders.IntegrationTests;

/// <summary>Scripts responses and records actual protobuf requests and metadata at the Licensing wire boundary.</summary>
internal sealed class OrdersLicenseScript
{
    private readonly ConcurrentDictionary<string, Func<GetCurrentLicenseRequest, ServerCallContext, Task<GetCurrentLicenseResponse>>> _handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<LicenseCall> _calls = new();

    internal static GetCurrentLicenseResponse Envelope(uint revision = 1) => new()
    {
        License = new LicenseEnvelope
        {
            Document = "<License>Orders projection fixture</License>",
            KeyId = "fixture-key",
            Revision = revision,
            ExpiresAt = Timestamp.FromDateTimeOffset(DateTimeOffset.UnixEpoch.AddYears(100)),
        },
    };

    internal static RpcException Failure(StatusCode status, params string[] errorCodes)
    {
        var trailers = new Metadata();
        AddTrailers(trailers, errorCodes);
        return new RpcException(new Status(status, "Scripted Licensing outcome."), trailers);
    }

    internal static void AddTrailers(Metadata metadata, IEnumerable<string> errorCodes)
    {
        foreach (var code in errorCodes)
        {
            metadata.Add(CommerceRpc.ErrorTrailer, code);
        }
    }

    internal IReadOnlyList<LicenseCall> Calls(Guid orderId) =>
        [.. _calls.Where(call => string.Equals(call.Request.OrderId, orderId.ToString("D"), StringComparison.Ordinal))];

    internal void OnLookup(Guid orderId, Func<GetCurrentLicenseRequest, ServerCallContext, Task<GetCurrentLicenseResponse>> handler) =>
        _handlers[orderId.ToString("D")] = handler;

    internal void Provide(Guid orderId, uint signedRevision = 1) => OnLookup(orderId, (_, _) => Task.FromResult(Envelope(signedRevision)));

    internal Task<GetCurrentLicenseResponse> LookupAsync(GetCurrentLicenseRequest request, ServerCallContext context)
    {
        _calls.Enqueue(new LicenseCall(request.Clone(), [.. context.RequestHeaders.Where(entry => !entry.IsBinary)
            .Select(entry => new KeyValuePair<string, string>(entry.Key, entry.Value)),]));
        return _handlers.TryGetValue(request.OrderId, out var handler)
            ? handler(request, context)
            : Task.FromException<GetCurrentLicenseResponse>(Failure(StatusCode.NotFound, CommerceErrorCodes.NotFound));
    }

    internal sealed record LicenseCall(GetCurrentLicenseRequest Request, IReadOnlyList<KeyValuePair<string, string>> Metadata)
    {
        public override string ToString() => $"{Request.OrderId} generation {Request.DesiredRevision}";
    }
}
