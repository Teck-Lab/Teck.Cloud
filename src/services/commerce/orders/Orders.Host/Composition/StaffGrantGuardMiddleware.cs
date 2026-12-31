using System.Security.Claims;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;

namespace Teck.Cloud.Commerce.Orders.Host.Composition;

/// <summary>Enforces the Orders-owned primary staff grant before tenant resolution or any protected work.</summary>
/// <param name="next">The next pipeline delegate.</param>
/// <param name="logger">The scoped audit logger; never receives tokens, search text or order payloads.</param>
public sealed partial class StaffGrantGuardMiddleware(RequestDelegate next, ILogger<StaffGrantGuardMiddleware> logger)
{
    /// <summary>Resolves the staff grant before OperationScopeMiddleware can consult the directory or dispatch work.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <param name="options">The trusted commerce identity boundaries.</param>
    /// <param name="scopes">The factory used for the isolated actor-bound grant query scope.</param>
    /// <returns>The pipeline task.</returns>
    public Task InvokeAsync(HttpContext context, CommerceAuthOptions options, IServiceScopeFactory scopes)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scopes);
        var requirement = context.GetEndpoint()?.Metadata.GetMetadata<StaffGrantRequirement>();
        return requirement is null
            ? next(context)
            : InvokeGuardedAsync(context, options, scopes, requirement);
    }

    private static bool TryResolvePrincipal(ClaimsPrincipal principal, string expectedIssuer, out string subject)
    {
        subject = string.Empty;
        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var issuers = principal.FindAll("iss").Take(2).ToArray();
        var subjects = principal.FindAll("sub").Take(2).ToArray();
        if (issuers.Length != 1
            || subjects.Length != 1
            || !string.Equals(issuers[0].Value.TrimEnd('/'), expectedIssuer, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(subjects[0].Value)
            || subjects[0].Value.Length > 128)
        {
            return false;
        }

        subject = subjects[0].Value;
        return true;
    }

    private static string[]? NormalizeAndSort(IReadOnlyList<string> values)
    {
        var normalized = new List<string>(values.Count);
        foreach (var value in values)
        {
            if (!Guid.TryParseExact(value, "D", out var parsed)
                || !string.Equals(parsed.ToString("D"), value, StringComparison.Ordinal))
            {
                return null;
            }

            normalized.Add(value);
        }

        normalized.Sort(StringComparer.Ordinal);
        return [.. normalized];
    }

    private static Task WriteProblemAsync(HttpContext context, int status, string code)
    {
        var problem = TypedResults.Problem(statusCode: status);
        problem.ProblemDetails.Extensions["code"] = code;
        return problem.ExecuteAsync(context);
    }

    private static async Task<string[]?> ReadGrantsAsync(
        IServiceScopeFactory scopes,
        StaffGrantRequirement requirement,
        string issuer,
        string subject,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var scope = scopes.CreateScope();
            var operation = scope.ServiceProvider.GetRequiredService<OperationContext>();
            operation.Initialize(DataScope.Global, subject);
            var reader = scope.ServiceProvider.GetRequiredService<IStaffGrantReader>();
            var grants = await reader.GetTenantIdsAsync(issuer, subject, requirement.Permission, deadline.Token).ConfigureAwait(false);
            return grants.IsError ? null : NormalizeAndSort(grants.Value);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    [LoggerMessage(
        EventId = 4101,
        Level = LogLevel.Information,
        Message = "Staff discovery authorization {Outcome} for actor {Actor} operation {Operation} targets [{Targets}]")]
    private static partial void LogDiscoveryAudit(ILogger logger, string outcome, string actor, string operation, string targets);

    private async Task InvokeGuardedAsync(
        HttpContext context,
        CommerceAuthOptions options,
        IServiceScopeFactory scopes,
        StaffGrantRequirement requirement)
    {
        var cancellationToken = context.RequestAborted;
        var issuer = options.AdminBoundary.Issuer.AbsoluteUri.TrimEnd('/');
        if (!TryResolvePrincipal(context.User, issuer, out var subject))
        {
            await WriteProblemAsync(context, StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden).ConfigureAwait(false);
            return;
        }

        var grants = await ReadGrantsAsync(scopes, requirement, issuer, subject, cancellationToken).ConfigureAwait(false);
        if (grants is null)
        {
            await UnavailableAsync(context, requirement, subject).ConfigureAwait(false);
            return;
        }

        if (requirement.RouteTenantParameter is { } parameter)
        {
            await EnforceTenantRouteAsync(context, requirement, grants, subject, parameter).ConfigureAwait(false);
            return;
        }

        if (grants.Length == 0)
        {
            Audit(requirement.Operation ?? "discovery", subject, [], "denied");
            await WriteProblemAsync(context, StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden).ConfigureAwait(false);
            return;
        }

        StaffGrantRequestContext.Set(context, new StaffGrantScope(issuer, subject, requirement.Permission, grants));
        Audit(requirement.Operation ?? "discovery", subject, grants, "allowed");
        await next(context).ConfigureAwait(false);
    }

    private Task EnforceTenantRouteAsync(
        HttpContext context,
        StaffGrantRequirement requirement,
        IReadOnlyList<string> grants,
        string subject,
        string parameter)
    {
        var raw = context.Request.RouteValues.TryGetValue(parameter, out var value) ? value as string : null;
        if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParseExact(raw, "D", out var routeTenant))
        {
            return WriteProblemAsync(context, StatusCodes.Status400BadRequest, CommerceErrorCodes.InvalidRequest);
        }

        var tenantId = routeTenant.ToString("D");
        if (!grants.Contains(tenantId, StringComparer.Ordinal))
        {
            if (requirement.Operation is { } operation)
            {
                Audit(operation, subject, [], "denied");
            }

            return WriteProblemAsync(context, StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden);
        }

        return next(context);
    }

    private Task UnavailableAsync(HttpContext context, StaffGrantRequirement requirement, string subject)
    {
        if (requirement.RouteTenantParameter is null)
        {
            Audit(requirement.Operation ?? "discovery", subject, [], "unavailable");
        }

        return WriteProblemAsync(context, StatusCodes.Status503ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable);
    }

    private void Audit(string operation, string subject, IReadOnlyList<string> targets, string outcome)
    {
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var joined = string.Join(',', targets);
        LogDiscoveryAudit(logger, outcome, subject, operation, joined);
    }
}
