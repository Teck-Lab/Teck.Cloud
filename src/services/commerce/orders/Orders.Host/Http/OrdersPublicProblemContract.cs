using System.Collections.Frozen;
using System.Data.Common;
using FluentValidation;
using Microsoft.AspNetCore.Http.HttpResults;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using StackExchange.Redis;
using ZiggyCreatures.Caching.Fusion;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Orders-owned public problem decisions for eligible HTTP operations.</summary>
internal sealed class OrdersPublicProblemContract : IPublicProblemContract
{
    private static readonly FrozenDictionary<string, string> ValidationRootPrefixes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OfferId"] = "selection.offerId",
            ["AddOnCodes"] = "selection.addOnCodes",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> KnownValidationRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "OfferId",
        "AddOnCodes",
        "Decision",
        "Reason",
        "ExpectedRevision",
        "PlacementId",
        "EvidenceReference",
        "OrderId",
        "Name",
        "Status",
        "MinAgeHours",
        "MaxAgeHours",
        "Limit",
        "Cursor",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public IResult? ForException(Exception exception, CancellationToken requestAborted) =>
        exception switch
        {
            ValidationException validation => TryMapValidation(validation),
            _ when IsKnownDependencyFailure(exception) => OrderProblems.DependencyUnavailable(),
            _ => null,
        };

    /// <inheritdoc/>
    public IResult? ForEmptyStatus(int statusCode) =>
        statusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden
            ? OrderProblems.ForStatus(statusCode)
            : null;

    private static ProblemHttpResult? TryMapValidation(ValidationException exception)
    {
        var failures = exception.Errors.ToArray();
        return failures.Length == 0
            || failures.Any(failure => !KnownValidationRoots.Contains(RootProperty(failure.PropertyName)))
            ? null
            : ValidationProblems.FromValidationFailures(failures, MapPropertyPath);
    }

    private static string RootProperty(string propertyName)
    {
        var separator = propertyName.IndexOfAny(['.', '[']);
        return separator < 0 ? propertyName : propertyName[..separator];
    }

    private static string MapPropertyPath(string path)
    {
        var separator = path.IndexOfAny(['.', '[']);
        var root = separator < 0 ? path : path[..separator];
        var suffix = separator < 0 ? string.Empty : path[separator..];
        return ValidationRootPrefixes.TryGetValue(root, out var prefix) ? prefix + suffix : path;
    }

    private static bool IsKnownDependencyFailure(Exception exception) =>
        exception is TenantDirectoryUnavailableException
            or DbException
            or RedisException
            or FusionCacheBackplaneException
            or FusionCacheDistributedCacheException
            or FusionCacheDistributedLockerException
            or FusionCacheSerializationException
        || AnyKnownInnerFailure(exception);

    private static bool AnyKnownInnerFailure(Exception exception)
    {
        var inner = exception.InnerException;
        while (inner is not null)
        {
            if (inner is TenantDirectoryUnavailableException
                or DbException
                or RedisException
                or FusionCacheBackplaneException
                or FusionCacheDistributedCacheException
                or FusionCacheDistributedLockerException
                or FusionCacheSerializationException)
            {
                return true;
            }

            inner = inner.InnerException;
        }

        return false;
    }
}
