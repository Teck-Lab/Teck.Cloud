using System.Text.Json;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

internal static class CommerceMutationBody
{
    internal enum Shape
    {
        Basket = 0,
        Checkout = 1,
        Decision = 2,
        PlacementEvidence = 3,
        Selection = 4,
    }

    internal static async Task<JsonDocument?> ReadAsync(Stream stream, Shape shape, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions { AllowDuplicateProperties = false },
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }

        if (HasOnlyDeclaredMembers(document.RootElement, shape))
        {
            return document;
        }

        document.Dispose();
        return null;
    }

    internal static JsonElement Member(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static string? ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static uint? ReadRevision(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var revision) ? revision : null;

    internal static string[]? ReadAddOns(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var codes = new string[value.GetArrayLength()];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (ReadString(item) is not { } code)
            {
                return null;
            }

            codes[index++] = code;
        }

        return codes;
    }

    private static bool HasOnlyDeclaredMembers(JsonElement element, Shape shape)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var properties = element.EnumerateObject();
        while (properties.MoveNext())
        {
            if (!IsDeclared(properties.Current, shape))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDeclared(JsonProperty property, Shape shape) => shape switch
    {
        Shape.Basket => property.NameEquals("expectedRevision"u8)
            || (property.NameEquals("selection"u8) && (property.Value.ValueKind == JsonValueKind.Null
                || HasOnlyDeclaredMembers(property.Value, Shape.Selection))),
        Shape.Checkout => property.NameEquals("basketRevision"u8),
        Shape.Decision => property.NameEquals("decision"u8) || property.NameEquals("reason"u8) || property.NameEquals("expectedRevision"u8),
        Shape.PlacementEvidence => property.NameEquals("placementId"u8) || property.NameEquals("evidenceReference"u8) || property.NameEquals("expectedRevision"u8),
        Shape.Selection => property.NameEquals("offerId"u8) || property.NameEquals("addOnCodes"u8),
        _ => false,
    };
}
