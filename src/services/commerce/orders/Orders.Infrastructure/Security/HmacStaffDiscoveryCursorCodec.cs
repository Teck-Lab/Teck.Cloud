using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ErrorOr;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Security;

/// <summary>HMAC-protected, expiring, scope-bound continuations for bounded staff discovery.</summary>
/// <param name="options">The required cursor signing configuration.</param>
/// <param name="clock">The application clock used to issue and validate cursor expiry.</param>
public sealed class HmacStaffDiscoveryCursorCodec(IOptions<OrderCursorOptions> options, TimeProvider clock) : IStaffDiscoveryCursorCodec
{
    private const int MaximumCursorLength = 512;
    private const int CurrentVersion = 3;
    private const string SearchOperation = "search";
    private const string QueueOperation = "queue";

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly byte[] _key = Encoding.UTF8.GetBytes(
        !string.IsNullOrWhiteSpace(options.Value.SigningKey) && options.Value.SigningKey.Length >= 32
            ? options.Value.SigningKey
            : throw new InvalidOperationException("CommerceOrders:Cursor:SigningKey with at least 32 characters is required."));

    /// <inheritdoc/>
    public string EncodeSearch(StaffCursorIdentity scope, string normalizedQuery, uint limit, StaffSearchCursorPosition position)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedQuery);
        ArgumentNullException.ThrowIfNull(position);
        var now = clock.GetUtcNow().UtcTicks;
        var payload = new CursorPayload(
            Version: CurrentVersion,
            Operation: SearchOperation,
            ScopeHash: HashScope(scope),
            QueryHash: HashQuery(normalizedQuery),
            Status: null,
            MinAgeHours: null,
            MaxAgeHours: null,
            Limit: limit,
            ReferenceTime: null,
            CreatedAt: null,
            SortKey: position.DisplayNameHash,
            OrderId: null,
            TenantId: position.TenantId,
            IssuedAt: now,
            ExpiresAt: now + Lifetime.Ticks);
        return Protect(payload);
    }

    /// <inheritdoc/>
    public ErrorOr<StaffSearchCursorPosition> DecodeSearch(StaffCursorIdentity scope, string normalizedQuery, uint limit, string cursor)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedQuery);
        var decoded = Unprotect(cursor);
        if (decoded.IsError)
        {
            return decoded.FirstError;
        }

        var payload = decoded.Value;
        return string.Equals(payload.Operation, SearchOperation, StringComparison.Ordinal)
            && string.Equals(payload.ScopeHash, HashScope(scope), StringComparison.Ordinal)
            && string.Equals(payload.QueryHash, HashQuery(normalizedQuery), StringComparison.Ordinal)
            && payload.Limit == limit
            && IsCanonicalTenant(payload.TenantId)
            && IsDisplayNameHash(payload.SortKey)
            ? new StaffSearchCursorPosition(payload.TenantId!, payload.SortKey!)
            : Invalid();
    }

    /// <inheritdoc/>
    public string EncodeQueue(
        StaffCursorIdentity scope,
        StaffQueueFilter filter,
        uint limit,
        DateTimeOffset referenceTime,
        StaffQueueCursorPosition position)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(position);
        var now = clock.GetUtcNow().UtcTicks;
        var payload = new CursorPayload(
            Version: CurrentVersion,
            Operation: QueueOperation,
            ScopeHash: HashScope(scope),
            QueryHash: null,
            Status: filter.Status,
            MinAgeHours: filter.MinAgeHours,
            MaxAgeHours: filter.MaxAgeHours,
            Limit: limit,
            ReferenceTime: referenceTime.UtcTicks,
            CreatedAt: position.CreatedAt.UtcTicks,
            SortKey: position.SortKey,
            OrderId: position.OrderId,
            TenantId: null,
            IssuedAt: now,
            ExpiresAt: now + Lifetime.Ticks);
        return Protect(payload);
    }

    /// <inheritdoc/>
    public ErrorOr<(DateTimeOffset ReferenceTime, StaffQueueCursorPosition Position)> DecodeQueue(
        StaffCursorIdentity scope,
        StaffQueueFilter filter,
        uint limit,
        string cursor)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(filter);
        var decoded = Unprotect(cursor);
        if (decoded.IsError)
        {
            return decoded.FirstError;
        }

        var payload = decoded.Value;
        return string.Equals(payload.Operation, QueueOperation, StringComparison.Ordinal)
            && string.Equals(payload.ScopeHash, HashScope(scope), StringComparison.Ordinal)
            && string.Equals(payload.Status, filter.Status, StringComparison.Ordinal)
            && payload.MinAgeHours == filter.MinAgeHours
            && payload.MaxAgeHours == filter.MaxAgeHours
            && payload.Limit == limit
            && TryTimestamp(payload.ReferenceTime, out var referenceTime)
            && BuildPosition(payload) is { } position
            ? (referenceTime, position)
            : Invalid();
    }

    private static Error Invalid() =>
        Error.Validation("invalid_request", "The cursor is invalid for this operation.");

    private static StaffQueueCursorPosition? BuildPosition(CursorPayload payload) =>
        TryTimestamp(payload.CreatedAt, out var createdAt)
        && !string.IsNullOrWhiteSpace(payload.SortKey)
        && payload.SortKey.Length <= 36
        && payload.OrderId is { } orderId
        && orderId != Guid.Empty
            ? new StaffQueueCursorPosition(createdAt, payload.SortKey, orderId)
            : null;

    private static string HashScope(StaffCursorIdentity scope) =>
        HashText(string.Join('\n', scope.Issuer, scope.Subject));

    private static string HashQuery(string normalizedQuery) => HashText(normalizedQuery);

    private static string HashText(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsCanonicalTenant(string? value) =>
        Guid.TryParseExact(value, "D", out var parsed)
        && string.Equals(parsed.ToString("D"), value, StringComparison.Ordinal);

    private static bool IsDisplayNameHash(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool TryTimestamp(long? ticks, out DateTimeOffset value)
    {
        if (ticks is { } raw && raw >= DateTimeOffset.MinValue.UtcTicks && raw <= DateTimeOffset.MaxValue.UtcTicks)
        {
            value = new DateTimeOffset(raw, TimeSpan.Zero);
            return true;
        }

        value = default;
        return false;
    }

    private string Protect(CursorPayload payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        var signature = HMACSHA256.HashData(_key, bytes);
        return WebEncoders.Base64UrlEncode(bytes) + "." + WebEncoders.Base64UrlEncode(signature);
    }

    private ErrorOr<CursorPayload> Unprotect(string cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > MaximumCursorLength)
        {
            return Invalid();
        }

        var parts = cursor.Split('.');
        if (parts.Length != 2)
        {
            return Invalid();
        }

        byte[] payload;
        byte[] provided;
        try
        {
            payload = WebEncoders.Base64UrlDecode(parts[0]);
            provided = WebEncoders.Base64UrlDecode(parts[1]);
        }
        catch (FormatException)
        {
            return Invalid();
        }

        var expected = HMACSHA256.HashData(_key, payload);
        if (provided.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(provided, expected))
        {
            return Invalid();
        }

        CursorPayload? decoded;
        try
        {
            decoded = JsonSerializer.Deserialize<CursorPayload>(payload, SerializerOptions);
        }
        catch (JsonException)
        {
            return Invalid();
        }

        var now = clock.GetUtcNow().UtcTicks;
        return decoded is { Version: CurrentVersion }
            && decoded.IssuedAt <= decoded.ExpiresAt
            && decoded.ExpiresAt > now
            && decoded.ExpiresAt - decoded.IssuedAt <= Lifetime.Ticks
            ? decoded
            : Invalid();
    }

    private sealed record CursorPayload(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("o")] string Operation,
        [property: JsonPropertyName("h")] string ScopeHash,
        [property: JsonPropertyName("q")] string? QueryHash,
        [property: JsonPropertyName("s")] string? Status,
        [property: JsonPropertyName("n")] int? MinAgeHours,
        [property: JsonPropertyName("x")] int? MaxAgeHours,
        [property: JsonPropertyName("l")] uint Limit,
        [property: JsonPropertyName("f")] long? ReferenceTime,
        [property: JsonPropertyName("c")] long? CreatedAt,
        [property: JsonPropertyName("k")] string? SortKey,
        [property: JsonPropertyName("i")] Guid? OrderId,
        [property: JsonPropertyName("t")] string? TenantId,
        [property: JsonPropertyName("a")] long IssuedAt,
        [property: JsonPropertyName("e")] long ExpiresAt);
}
