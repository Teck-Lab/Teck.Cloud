using System.Text.Json;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Models;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Projects an upstream Problem onto only the allowlisted frozen fields.</summary>
internal static class CommerceProblemProjection
{
    private const int MaximumCodeLength = 64;
    private const int MaximumDetailLength = 1024;
    private const int MaximumInstanceLength = 512;

    /// <summary>Reads one upstream Problem and validates its status, code and per-operation allowlist.</summary>
    /// <param name="body">The bounded upstream Problem body.</param>
    /// <param name="actualStatus">The actual upstream HTTP status.</param>
    /// <param name="route">The matched public operation.</param>
    /// <param name="problem">The projected problem on success; otherwise null.</param>
    /// <returns>True only for a declared, well-formed Problem response.</returns>
    internal static bool TryProject(ReadOnlyMemory<byte> body, int actualStatus, CommerceEdgeRoute route, out CommerceProblemView? problem)
    {
        ArgumentNullException.ThrowIfNull(route);
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryRequiredString(root, "type", int.MaxValue, out var type)
                || !TryRequiredString(root, "title", int.MaxValue, out var title)
                || !TryStatus(root, actualStatus, out var status)
                || !TryRequiredString(root, "code", MaximumCodeLength, out var code)
                || !CommerceProblemFactory.IsKnown(code)
                || CommerceProblemFactory.StatusOf(code) != status
                || !route.Allows(status, code)
                || !TryOptionalString(root, "detail", MaximumDetailLength, out var detail)
                || !TryOptionalString(root, "instance", MaximumInstanceLength, out var instance))
            {
                return false;
            }

            problem = new CommerceProblemView
            {
                Type = type,
                Title = title,
                Status = status,
                Code = code,
                Detail = detail,
                Instance = instance,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryRequiredString(JsonElement root, string name, int maximumLength, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (string.IsNullOrEmpty(text) || text.Length > maximumLength)
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryOptionalString(JsonElement root, string name, int maximumLength, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element))
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (text is null || text.Length > maximumLength)
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryStatus(JsonElement root, int expected, out int status)
    {
        status = 0;
        return root.TryGetProperty("status", out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out status)
            && status == expected;
    }
}
