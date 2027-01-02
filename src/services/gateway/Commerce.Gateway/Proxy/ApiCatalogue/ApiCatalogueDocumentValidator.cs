using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Validates and confines a fetched OpenAPI document before any byte may be cached or served.</summary>
internal static class ApiCatalogueDocumentValidator
{
    internal static readonly HashSet<string> OperationNames =
    [
        with(StringComparer.Ordinal),
        "get",
        "put",
        "post",
        "delete",
        "options",
        "head",
        "patch",
        "trace",
    ];

    private static readonly HashSet<string> ReferenceNames =
    [
        with(StringComparer.Ordinal),
        "$ref",
        "$dynamicRef",
        "$recursiveRef",
    ];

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
            var anchors = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (root.ValueKind != JsonValueKind.Object
                || !HasExpectedIdentity(root, binding)
                || !TryCollectAnchors(root, anchors)
                || !TryValidateNode(root, root, anchors)
                || !TryValidateOperations(root, anchors, binding))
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

    private static bool TryCollectAnchors(JsonElement element, Dictionary<string, JsonElement> anchors)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (IsAnchorProperty(property.Name) && !TryAddAnchor(property, element, anchors))
                {
                    return false;
                }

                if (!TryCollectAnchors(property.Value, anchors))
                {
                    return false;
                }
            }

            return true;
        }

        return element.ValueKind != JsonValueKind.Array
            || element.EnumerateArray().All(item => TryCollectAnchors(item, anchors));
    }

    private static bool TryAddAnchor(
        JsonProperty property,
        JsonElement element,
        Dictionary<string, JsonElement> anchors) =>
        property.Value.ValueKind == JsonValueKind.String
        && property.Value.GetString() is { } anchor
        && IsCanonicalAnchor(anchor)
        && anchors.TryAdd(anchor, element);

    private static bool IsAnchorProperty(string name) =>
        string.Equals(name, "$anchor", StringComparison.Ordinal)
        || string.Equals(name, "$dynamicAnchor", StringComparison.Ordinal);

    private static bool IsCanonicalAnchor(string value) => value.Length > 0;

    private static bool TryValidateNode(
        JsonElement element,
        JsonElement root,
        Dictionary<string, JsonElement> anchors)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            return element.EnumerateObject()
                .All(property => names.Add(property.Name) && TryValidateProperty(property, root, anchors));
        }

        return element.ValueKind != JsonValueKind.Array
            || element.EnumerateArray().All(item => TryValidateNode(item, root, anchors));
    }

    private static bool TryValidateProperty(
        JsonProperty property,
        JsonElement root,
        Dictionary<string, JsonElement> anchors)
    {
        // $id establishes a new schema resource and retargets every relative
        // reference under it. The catalogue accepts only references that are
        // resolved against this one validated document, so base changes fail closed.
        if (string.Equals(property.Name, "$id", StringComparison.Ordinal))
        {
            return false;
        }

        if (ReferenceNames.Contains(property.Name))
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var reference = property.Value.GetString();
            if (reference is null
                || reference.Length < 1
                || reference[0] != '#'
                || !TryResolveLocalReference(root, anchors, reference, out _))
            {
                return false;
            }
        }

        return TryValidateNode(property.Value, root, anchors);
    }

    private static bool TryResolveLocalReference(
        JsonElement root,
        Dictionary<string, JsonElement> anchors,
        string reference,
        out JsonElement resolved)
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
            return anchors.TryGetValue(Uri.UnescapeDataString(fragment), out resolved);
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

    private static bool TryValidateOperations(
        JsonElement root,
        Dictionary<string, JsonElement> anchors,
        ApiCatalogueDocumentBinding binding)
    {
        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        return TryValidateOperationMap(root, "paths", anchors, binding, operationIds, isPathMap: true)
            && TryValidateOperationMap(root, "webhooks", anchors, binding, operationIds, isPathMap: false);
    }

    private static bool TryValidateOperationMap(
        JsonElement root,
        string name,
        Dictionary<string, JsonElement> anchors,
        ApiCatalogueDocumentBinding binding,
        HashSet<string> operationIds,
        bool isPathMap)
    {
        if (!root.TryGetProperty(name, out var map))
        {
            return true;
        }

        if (map.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var entry in map.EnumerateObject())
        {
            if (IsSpecificationExtension(entry.Name))
            {
                continue;
            }

            if (isPathMap && !IsValidPathTemplate(entry.Name))
            {
                return false;
            }

            if (!TryResolvePathItem(root, anchors, entry.Value, out var pathItem)
                || !TryValidatePathItem(pathItem, entry.Name, isPathMap, binding, operationIds))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryResolvePathItem(
        JsonElement root,
        Dictionary<string, JsonElement> anchors,
        JsonElement pathItem,
        out JsonElement resolved)
    {
        resolved = pathItem;
        var references = new HashSet<string>(StringComparer.Ordinal);
        while (resolved.ValueKind == JsonValueKind.Object
            && resolved.TryGetProperty("$ref", out var referenceProperty))
        {
            if (referenceProperty.ValueKind != JsonValueKind.String
                || referenceProperty.GetString() is not { } reference
                || reference.Length < 2
                || !TryResolveLocalReference(root, anchors, reference, out var target)
                || !references.Add(reference))
            {
                return false;
            }

            // A Path Item Object with both $ref and sibling fields has undefined
            // merge behavior in OpenAPI. Reject it instead of guessing the surface.
            if (resolved.EnumerateObject().Any(member => !string.Equals(member.Name, "$ref", StringComparison.Ordinal)))
            {
                return false;
            }

            resolved = target;
        }

        return resolved.ValueKind == JsonValueKind.Object;
    }

    private static bool TryValidatePathItem(
        JsonElement pathItem,
        string pathOrName,
        bool isPathMap,
        ApiCatalogueDocumentBinding binding,
        HashSet<string> operationIds) =>
        pathItem.EnumerateObject().All(member =>
            !OperationNames.Contains(member.Name)
            || TryValidateOperation(member.Value, member.Name, pathOrName, isPathMap, binding, operationIds));

    private static bool TryValidateOperation(
        JsonElement operation,
        string method,
        string pathOrName,
        bool isPathMap,
        ApiCatalogueDocumentBinding binding,
        HashSet<string> operationIds)
    {
        if (operation.ValueKind != JsonValueKind.Object
            || !operation.TryGetProperty("operationId", out var operationId)
            || operationId.ValueKind != JsonValueKind.String
            || operationId.GetString() is not { } id
            || string.IsNullOrWhiteSpace(id)
            || (binding.Prefix is null && !binding.OperationIds.Contains(id))
            || !operationIds.Add(id))
        {
            return false;
        }

        if (binding.Prefix is null)
        {
            return !binding.OperationLocations.TryGetValue(id, out var expected)
                || string.Equals(expected, method.ToUpperInvariant() + " " + StripPathConstraints(pathOrName), StringComparison.Ordinal);
        }

        // FastEndpoints can carry a still-active earlier endpoint into a later release.
        var separator = pathOrName.Length > 2 ? pathOrName.AsSpan(2).IndexOf('/') + 2 : -1;
        return isPathMap && separator > 2 && pathOrName[1] == 'v'
            && int.TryParse(pathOrName.AsSpan(2, separator - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            && version > 0 && version <= binding.MajorVersion
            && pathOrName.AsSpan(separator).StartsWith(binding.Prefix + "/", StringComparison.Ordinal);
    }

    private static bool IsValidPathTemplate(string path)
    {
        if (path.Length < 1 || path[0] != '/')
        {
            return false;
        }

        var insideParameter = false;
        var parameterLength = 0;
        foreach (var character in path)
        {
            if (insideParameter)
            {
                if (character == '}')
                {
                    if (parameterLength == 0)
                    {
                        return false;
                    }

                    insideParameter = false;
                    parameterLength = 0;
                }
                else if (character is '{' or '?')
                {
                    return false;
                }
                else
                {
                    parameterLength++;
                }

                continue;
            }

            if (character == '{')
            {
                insideParameter = true;
                continue;
            }

            if (character is '}' or '?' or '#')
            {
                return false;
            }
        }

        return !insideParameter;
    }

    private static string StripPathConstraints(string path)
    {
        if (!path.AsSpan().Contains(':'))
        {
            return path;
        }

        var builder = new StringBuilder(path.Length);
        var insideParameter = false;
        var skippingConstraint = false;
        foreach (var character in path)
        {
            if (character == '{')
            {
                insideParameter = true;
                skippingConstraint = false;
                _ = builder.Append(character);
                continue;
            }

            if (insideParameter && character == ':')
            {
                skippingConstraint = true;
                continue;
            }

            if (character == '}')
            {
                insideParameter = false;
                skippingConstraint = false;
                _ = builder.Append(character);
                continue;
            }

            if (!skippingConstraint)
            {
                _ = builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static bool IsSpecificationExtension(string name) =>
        name.StartsWith("x-", StringComparison.OrdinalIgnoreCase);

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
