using System.Text.Json;
using System.Text.Json.Nodes;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

internal static class CommerceMutationBody
{
    internal static async Task<JsonObject?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            return await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static uint? ReadRevision(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<uint>(out var revision) ? revision : null;

    internal static string[]? ReadAddOns(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            return null;
        }

        var codes = new string[array.Count];
        for (var index = 0; index < array.Count; index++)
        {
            if (ReadString(array[index]) is not { } code)
            {
                return null;
            }

            codes[index] = code;
        }

        return codes;
    }
}
