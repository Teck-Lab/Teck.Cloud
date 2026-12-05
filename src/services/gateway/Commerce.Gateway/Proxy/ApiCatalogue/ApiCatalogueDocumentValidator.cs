using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Validates and confines a fetched OpenAPI document before any byte may be cached or served.</summary>
internal static class ApiCatalogueDocumentValidator
{
    private static readonly HashSet<string> OperationNames = new(StringComparer.Ordinal)
    {
        "get",
        "put",
        "post",
        "delete",
        "options",
        "head",
        "patch",
        "trace",
    };

    /// <summary>Validates identity, version, local references and duplicate keys, then strips every OpenAPI server entry.</summary>
    /// <param name="body">The raw upstream body.</param>
    /// <param name="binding">The trusted binding the document must describe.</param>
    /// <param name="stripped">The validated document with every OpenAPI <c lang="text">servers</c> entry removed.</param>
    /// <returns>True only when the whole document is confined and valid.</returns>
    internal static bool TryValidate(byte[] body, ApiCatalogueDocumentBinding binding, out byte[] stripped)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(binding);
        stripped = [];
        if (body.Length is 0 or > ApiCatalogueContracts.MaximumDocumentBytes)
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !HasExpectedIdentity(root, binding)
                || !TryValidateNode(root, root)
                || !TryValidateOperations(root, binding))
            {
                return false;
            }

            stripped = StripServers(root);
            return true;
        }
    }

    private static bool HasExpectedIdentity(JsonElement root, ApiCatalogueDocumentBinding binding) =>
        root.TryGetProperty("openapi", out var openapi)
        && openapi.ValueKind == JsonValueKind.String
        && Version.TryParse(openapi.GetString(), out var version)
        && version.Major == 3
        && root.TryGetProperty("info", out var info)
        && info.ValueKind == JsonValueKind.Object
        && info.TryGetProperty("version", out var documentVersion)
        && documentVersion.ValueKind == JsonValueKind.String
        && TryReadMajorVersion(documentVersion.GetString()!, out var major)
        && major == binding.MajorVersion
        && root.TryGetProperty("x-teck-document-id", out var documentId)
        && documentId.ValueKind == JsonValueKind.String
        && string.Equals(documentId.GetString(), binding.Id, StringComparison.Ordinal)
        && IsOptionalObject(root, "paths")
        && IsOptionalObject(root, "webhooks");

    private static bool IsOptionalObject(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Object;

    private static bool TryReadMajorVersion(string value, out int major)
    {
        major = 0;
        var length = 0;
        while (length < value.Length && char.IsAsciiDigit(value[length]))
        {
            length++;
        }

        return length > 0
            && int.TryParse(value.AsSpan(0, length), NumberStyles.None, CultureInfo.InvariantCulture, out major);
    }

    private static bool TryValidateNode(JsonElement element, JsonElement root)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            return element.EnumerateObject()
                .All(property => names.Add(property.Name) && TryValidateProperty(property, root));
        }

        return element.ValueKind != JsonValueKind.Array
            || element.EnumerateArray().All(item => TryValidateNode(item, root));
    }

    private static bool TryValidateProperty(JsonProperty property, JsonElement root)
    {
        if (IsReferenceProperty(property.Name))
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var reference = property.Value.GetString();
            if (reference is null
                || reference.Length < 1
                || reference[0] != '#'
                || !TryResolveLocalReference(root, reference, out _))
            {
                return false;
            }
        }

        return (property.Value.ValueKind == JsonValueKind.String
                || !string.Equals(property.Name, "$id", StringComparison.Ordinal))
            && TryValidateNode(property.Value, root);
    }

    private static bool IsReferenceProperty(string name) =>
        string.Equals(name, "$ref", StringComparison.Ordinal)
        || string.Equals(name, "$dynamicRef", StringComparison.Ordinal);

    private static bool TryResolveLocalReference(JsonElement root, string reference, out JsonElement resolved)
    {
        resolved = default;
        var fragment = reference[1..];
        if (fragment.Length == 0)
        {
            resolved = root;
            return true;
        }

        if (fragment[0] != '/')
        {
            return TryFindAnchor(root, Uri.UnescapeDataString(fragment), out resolved);
        }

        var current = root;
        var segments = fragment.Split('/');
        for (var index = 1; index < segments.Length; index++)
        {
            var token = Uri.UnescapeDataString(segments[index])
                .Replace("~1", "/", StringComparison.Ordinal)
                .Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(token, out var property))
            {
                current = property;
                continue;
            }

            if (current.ValueKind == JsonValueKind.Array
                && token.Length > 0
                && (token.Length == 1 || token[0] != '0')
                && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var indexValue)
                && indexValue >= 0
                && indexValue < current.GetArrayLength())
            {
                current = current[indexValue];
                continue;
            }

            return false;
        }

        resolved = current;
        return true;
    }

    private static bool TryFindAnchor(JsonElement element, string anchor, out JsonElement resolved)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if ((string.Equals(property.Name, "$anchor", StringComparison.Ordinal)
                        || string.Equals(property.Name, "$dynamicAnchor", StringComparison.Ordinal))
                    && property.Value.ValueKind == JsonValueKind.String
                    && string.Equals(property.Value.GetString(), anchor, StringComparison.Ordinal))
                {
                    resolved = element;
                    return true;
                }

                if (TryFindAnchor(property.Value, anchor, out resolved))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (TryFindAnchor(item, anchor, out resolved))
                {
                    return true;
                }
            }
        }

        resolved = default;
        return false;
    }

    private static bool TryValidateOperations(JsonElement root, ApiCatalogueDocumentBinding binding)
    {
        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        return TryValidateOperationMap(root, "paths", binding, operationIds)
            && TryValidateOperationMap(root, "webhooks", binding, operationIds);
    }

    private static bool TryValidateOperationMap(
        JsonElement root,
        string name,
        ApiCatalogueDocumentBinding binding,
        HashSet<string> operationIds)
    {
        return !root.TryGetProperty(name, out var map)
            || (map.ValueKind == JsonValueKind.Object
                && map.EnumerateObject().All(path =>
                    IsSpecificationExtension(path.Name)
                    || TryValidatePathItem(path.Value, root, binding, operationIds)));
    }

    private static bool IsSpecificationExtension(string name) =>
        name.StartsWith("x-", StringComparison.OrdinalIgnoreCase);

    private static bool TryValidatePathItem(
        JsonElement pathItem,
        JsonElement root,
        ApiCatalogueDocumentBinding binding,
        HashSet<string> operationIds)
    {
        var pending = new Stack<JsonElement>();
        var references = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(pathItem);
        while (pending.TryPop(out var current))
        {
            if (current.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var member in current.EnumerateObject())
            {
                if (string.Equals(member.Name, "$ref", StringComparison.Ordinal))
                {
                    if (member.Value.ValueKind != JsonValueKind.String
                        || member.Value.GetString() is not { } reference
                        || !TryResolveLocalReference(root, reference, out var target))
                    {
                        return false;
                    }

                    if (references.Add(reference))
                    {
                        pending.Push(target);
                    }

                    continue;
                }

                if (OperationNames.Contains(member.Name)
                    && !TryValidateOperation(member.Value, binding, operationIds))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryValidateOperation(
        JsonElement operation,
        ApiCatalogueDocumentBinding binding,
        HashSet<string> operationIds) =>
        operation.ValueKind == JsonValueKind.Object
        && operation.TryGetProperty("operationId", out var operationId)
        && operationId.ValueKind == JsonValueKind.String
        && operationId.GetString() is { } id
        && binding.OperationIds.Contains(id)
        && operationIds.Add(id);

    private static byte[] StripServers(JsonElement root)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, "servers", StringComparison.Ordinal))
                {
                    continue;
                }

                writer.WritePropertyName(property.Name);
                if (string.Equals(property.Name, "paths", StringComparison.Ordinal)
                    || string.Equals(property.Name, "webhooks", StringComparison.Ordinal))
                {
                    WritePathMap(property.Value, writer);
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WritePathMap(JsonElement paths, Utf8JsonWriter writer)
    {
        if (paths.ValueKind != JsonValueKind.Object)
        {
            paths.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        foreach (var path in paths.EnumerateObject())
        {
            writer.WritePropertyName(path.Name);
            WritePathItem(path.Value, writer);
        }

        writer.WriteEndObject();
    }

    private static void WritePathItem(JsonElement pathItem, Utf8JsonWriter writer)
    {
        if (pathItem.ValueKind != JsonValueKind.Object)
        {
            pathItem.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        foreach (var member in pathItem.EnumerateObject())
        {
            if (string.Equals(member.Name, "servers", StringComparison.Ordinal))
            {
                continue;
            }

            writer.WritePropertyName(member.Name);
            if (OperationNames.Contains(member.Name))
            {
                WriteOperation(member.Value, writer);
            }
            else
            {
                member.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteOperation(JsonElement operation, Utf8JsonWriter writer)
    {
        if (operation.ValueKind != JsonValueKind.Object)
        {
            operation.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        foreach (var member in operation.EnumerateObject())
        {
            if (string.Equals(member.Name, "servers", StringComparison.Ordinal))
            {
                continue;
            }

            writer.WritePropertyName(member.Name);
            member.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }
}
