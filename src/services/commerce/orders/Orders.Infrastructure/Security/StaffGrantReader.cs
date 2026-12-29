using System.Data.Common;
using ErrorOr;
using Npgsql;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Security;

/// <summary>Reads staff grant assignments from the authoritative Orders primary connection.</summary>
/// <param name="dataSource">The write-primary data source; the grant check never reads the replica.</param>
public sealed class StaffGrantReader(NpgsqlDataSource dataSource) : IStaffGrantReader
{
    private const int MaximumOrganizations = 32;
    private const int QueryTimeoutSeconds = 5;

    private static readonly Error Unavailable =
        Error.Failure(CommerceErrorCodes.DependencyUnavailable, "Staff grant authority is unavailable.");

    /// <inheritdoc/>
    public Task<ErrorOr<IReadOnlyList<string>>> GetTenantIdsAsync(
        string issuer,
        string subject,
        string permission,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        return GetTenantIdsCoreAsync(issuer, subject, permission, cancellationToken);
    }

    private static bool TryNormalizeTenantId(string value, out string tenantId)
    {
        tenantId = string.Empty;
        if (!Guid.TryParseExact(value, "D", out var parsed))
        {
            return false;
        }

        tenantId = parsed.ToString("D");
        return string.Equals(tenantId, value, StringComparison.Ordinal);
    }

    private async Task<ErrorOr<IReadOnlyList<string>>> GetTenantIdsCoreAsync(
        string issuer,
        string subject,
        string permission,
        CancellationToken cancellationToken)
    {
        try
        {
            var command = dataSource.CreateCommand(
                """SELECT DISTINCT "TenantId" FROM orders_authorization."StaffGrants" WHERE "Issuer" = $1 AND "Subject" = $2 AND "Permission" = $3 ORDER BY 1""");
            await using var commandLifetime = command.ConfigureAwait(false);
            command.CommandTimeout = QueryTimeoutSeconds;
            _ = command.Parameters.AddWithValue(issuer);
            _ = command.Parameters.AddWithValue(subject);
            _ = command.Parameters.AddWithValue(permission);
            var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using var readerLifetime = reader.ConfigureAwait(false);
            var tenants = new List<string>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var value = reader.GetString(0);
                if (!TryNormalizeTenantId(value, out var tenantId))
                {
                    return Unavailable;
                }

                tenants.Add(tenantId);
                if (tenants.Count > MaximumOrganizations)
                {
                    return Unavailable;
                }
            }

            return tenants;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is NpgsqlException or DbException or TimeoutException or InvalidOperationException)
        {
            return Unavailable;
        }
    }
}
