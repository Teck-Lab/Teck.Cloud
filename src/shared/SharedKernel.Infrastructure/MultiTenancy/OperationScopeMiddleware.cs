using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Keycloak.AuthServices.Common.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Core.MultiTenancy;

namespace SharedKernel.Infrastructure.MultiTenancy;

/// <summary>Initializes one trusted tenant context after authentication and authorization.</summary>
/// <param name="next">The next middleware.</param>
public sealed class OperationScopeMiddleware(RequestDelegate next)
{
    /// <summary>Applies ownership metadata; ordinary tenant access requires a selected organization.</summary>
    /// <param name="http">The current request.</param>
    /// <param name="operation">Scoped operation identity.</param>
    /// <returns>The pipeline task.</returns>
    /// <exception cref="InvalidOperationException">Tenant endpoints have no registered directory.</exception>
    public async Task InvokeAsync(HttpContext http, OperationContext operation)
    {
        var metadata = http.GetEndpoint()?.Metadata.GetMetadata<OperationScope>();
        if (metadata is null)
        {
            await next(http).ConfigureAwait(false);
            return;
        }

        if (metadata == OperationScope.Global)
        {
            operation.Initialize(DataScope.Global, http.User.FindFirstValue("sub"));
        }
        else
        {
            var tenantId = await ResolveTenantAsync(http, metadata).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(tenantId))
            {
                await WriteForbiddenAsync(http).ConfigureAwait(false);
                return;
            }

            if (!Guid.TryParseExact(tenantId, "D", out var id)
                || (metadata.RouteParameter is not null
                    && !string.Equals(tenantId, id.ToString("D"), StringComparison.Ordinal)))
            {
                await WriteInvalidRequestAsync(http).ConfigureAwait(false);
                return;
            }

            tenantId = id.ToString("D");
            var directory = http.RequestServices.GetService<ITenantDirectory>()
                ?? throw new InvalidOperationException("Tenant endpoints require a registered ITenantDirectory.");
            await InvokeTenantAsync(http, operation, metadata, tenantId, directory).ConfigureAwait(false);
            return;
        }

        _ = Activity.Current?.SetTag("tenant.id", operation.Scope.TenantId);
        await next(http).ConfigureAwait(false);
    }

    private static async Task<string?> ResolveTenantAsync(HttpContext http, OperationScope metadata)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        if (metadata.AuthorizationPolicy is { } policy)
        {
            var authorization = http.RequestServices.GetRequiredService<IAuthorizationService>();
            var result = await authorization.AuthorizeAsync(http.User, http, policy).ConfigureAwait(false);
            return result.Succeeded && http.Request.RouteValues.TryGetValue(metadata.RouteParameter!, out var value)
                ? value as string
                : null;
        }

        return SingleOrganizationId(http.User);
    }

    private static Task WriteForbiddenAsync(HttpContext http) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "Forbidden",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "forbidden" })
            .ExecuteAsync(http);

    private static Task WriteInvalidRequestAsync(HttpContext http) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid request",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "invalid_request" })
            .ExecuteAsync(http);

    private static string? SingleOrganizationId(ClaimsPrincipal principal)
    {
        var value = principal.FindFirst("organization")?.Value;
        if (!string.IsNullOrWhiteSpace(value))
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                var ids = OrganizationIds(document.RootElement);
                if (ids.Length == 1)
                {
                    return ids[0];
                }
            }
            catch (JsonException)
            {
                if (Guid.TryParseExact(value, "D", out var id))
                {
                    return id.ToString("D");
                }
            }
        }

        try
        {
            var organizations = principal.GetOrganizations();
            return organizations.Count == 1 ? organizations[0].Id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

#pragma warning disable IDE0072, IDE0046, RCS1238, S3358 // JsonValueKind is intentionally open; nested conditionals are clearer.
    private static string[] OrganizationIds(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => [.. element.EnumerateArray().Select(OrganizationId).OfType<string>()],
        JsonValueKind.Object => [.. element.EnumerateObject().Select(property => property.Name).Where(IsOrganizationId)],
        JsonValueKind.String when OrganizationId(element) is { } id => [id],
        _ => [],
    };

    private static string? OrganizationId(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return NormalizeOrganizationId(element.GetString());
        }

        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("id", out var id))
        {
            return NormalizeOrganizationId(id.GetString());
        }

        return null;
    }
#pragma warning restore IDE0072, IDE0046, RCS1238, S3358

    private static string? NormalizeOrganizationId(string? value) =>
        Guid.TryParseExact(value, "D", out var id) ? id.ToString("D") : null;

    private static bool IsOrganizationId(string value) => NormalizeOrganizationId(value) is not null;

    private async Task InvokeTenantAsync(
        HttpContext http,
        OperationContext operation,
        OperationScope metadata,
        string tenantId,
        ITenantDirectory directory)
    {
        var originalAborted = http.RequestAborted;
        CancellationTokenSource? deadline = null;
        if (metadata.ActiveTenantDeadline is { } budget)
        {
            deadline = CancellationTokenSource.CreateLinkedTokenSource(originalAborted);
            deadline.CancelAfter(budget);
            http.RequestAborted = deadline.Token;
        }

        try
        {
            if (!await directory.IsActiveAsync(tenantId, http.RequestAborted).ConfigureAwait(false))
            {
                await WriteForbiddenAsync(http).ConfigureAwait(false);
                return;
            }

            operation.Initialize(DataScope.ForTenant(tenantId), http.User.FindFirstValue("sub"));
            _ = Activity.Current?.SetTag("tenant.id", operation.Scope.TenantId);
            await next(http).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (deadline?.IsCancellationRequested == true
            && !originalAborted.IsCancellationRequested)
        {
            throw new TenantDirectoryUnavailableException("The tenant directory is unavailable.", exception);
        }
        finally
        {
            if (deadline is not null)
            {
                http.RequestAborted = originalAborted;
                deadline.Dispose();
            }
        }
    }
}
