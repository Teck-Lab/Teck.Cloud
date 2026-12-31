using System.Globalization;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;

namespace Commerce.TestSupport;

/// <summary>Seeds and verifies explicit synthetic staff grants through the Orders operator procedures.</summary>
public static class CommerceStaffGrants
{
    /// <summary>The synthetic operator actor recorded by fixture provisioning.</summary>
    public const string FixtureActor = "commerce-fixture-operator";

    /// <summary>The synthetic approval reference recorded by fixture provisioning.</summary>
    public const string FixtureReason = "synthetic disposable fixture grant";

    /// <summary>Gets the exact trusted admin issuer used by the disposable staff tokens.</summary>
    /// <param name="keycloak">The shared disposable identity provider.</param>
    /// <returns>The configured admin issuer without a trailing slash.</returns>
    public static string Issuer(CommerceKeycloakFixture keycloak)
    {
        ArgumentNullException.ThrowIfNull(keycloak);
        return keycloak.Issuer.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>Seeds the standard synthetic staff matrix for both fixture organizations.</summary>
    /// <param name="keycloak">The shared disposable identity provider.</param>
    /// <param name="ordersConnection">The authoritative Orders primary owner connection.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The seeding task.</returns>
    public static async Task SeedStandardAsync(
        CommerceKeycloakFixture keycloak,
        string ordersConnection,
        CancellationToken cancellationToken)
    {
        var issuer = Issuer(keycloak);
        foreach (var tenant in new[] { keycloak.TenantOneId, keycloak.TenantTwoId })
        {
            foreach (var permission in new[]
            {
                CommerceAuth.OrdersReadPermission,
                CommerceAuth.OrdersDecidePermission,
                CommerceAuth.PlacementRecordPermission,
            })
            {
                _ = await GrantAsync(ordersConnection, issuer, keycloak.StaffFull.SubjectId, tenant, permission, cancellationToken).ConfigureAwait(false);
            }

            _ = await GrantAsync(ordersConnection, issuer, keycloak.StaffReadOnly.SubjectId, tenant, CommerceAuth.OrdersReadPermission, cancellationToken).ConfigureAwait(false);
            _ = await GrantAsync(ordersConnection, issuer, keycloak.StaffDecideOnly.SubjectId, tenant, CommerceAuth.OrdersDecidePermission, cancellationToken).ConfigureAwait(false);
            _ = await GrantAsync(ordersConnection, issuer, keycloak.StaffPlacementOnly.SubjectId, tenant, CommerceAuth.PlacementRecordPermission, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Applies one synthetic grant through the audited Orders operator procedure.</summary>
    /// <param name="ordersConnection">The authoritative Orders primary owner connection.</param>
    /// <param name="issuer">The exact trusted admin issuer.</param>
    /// <param name="subject">The immutable staff subject.</param>
    /// <param name="tenantId">The canonical customer organization UUID.</param>
    /// <param name="permission">The operation permission name.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <param name="actor">The operator actor recorded in the grant audit.</param>
    /// <param name="reason">The reason or approval reference recorded in the grant audit.</param>
    /// <returns>True when a new grant was inserted.</returns>
    public static async Task<bool> GrantAsync(
        string ordersConnection,
        string issuer,
        string subject,
        Guid tenantId,
        string permission,
        CancellationToken cancellationToken,
        string actor = FixtureActor,
        string reason = FixtureReason)
    {
        var result = await ExecuteScalarAsync(
            ordersConnection,
            "SELECT orders_authorization.grant_staff_permission($1, $2, $3, $4, $5, $6)",
            cancellationToken,
            actor,
            reason,
            issuer,
            subject,
            tenantId.ToString("D"),
            permission).ConfigureAwait(false);
        return result is true;
    }

    /// <summary>Revokes one synthetic grant through the audited Orders operator procedure.</summary>
    /// <param name="ordersConnection">The authoritative Orders primary owner connection.</param>
    /// <param name="issuer">The exact trusted admin issuer.</param>
    /// <param name="subject">The immutable staff subject.</param>
    /// <param name="tenantId">The canonical customer organization UUID.</param>
    /// <param name="permission">The operation permission name.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <param name="actor">The operator actor recorded in the grant audit.</param>
    /// <param name="reason">The reason or approval reference recorded in the grant audit.</param>
    /// <returns>True when a grant was removed.</returns>
    public static async Task<bool> RevokeAsync(
        string ordersConnection,
        string issuer,
        string subject,
        Guid tenantId,
        string permission,
        CancellationToken cancellationToken,
        string actor = FixtureActor,
        string reason = FixtureReason)
    {
        var result = await ExecuteScalarAsync(
            ordersConnection,
            "SELECT orders_authorization.revoke_staff_permission($1, $2, $3, $4, $5, $6)",
            cancellationToken,
            actor,
            reason,
            issuer,
            subject,
            tenantId.ToString("D"),
            permission).ConfigureAwait(false);
        return result is true;
    }

    /// <summary>Revokes every synthetic grant for one staff subject.</summary>
    /// <param name="ordersConnection">The authoritative Orders primary owner connection.</param>
    /// <param name="issuer">The exact trusted admin issuer.</param>
    /// <param name="subject">The immutable staff subject.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The number of removed grants.</returns>
    public static async Task<int> RevokeSubjectAsync(
        string ordersConnection,
        string issuer,
        string subject,
        CancellationToken cancellationToken)
    {
        var result = await ExecuteScalarAsync(
            ordersConnection,
            "SELECT orders_authorization.revoke_staff_subject($1, $2, $3, $4)",
            cancellationToken,
            FixtureActor,
            FixtureReason,
            issuer,
            subject).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    /// <summary>Reads the committed grant tuples for one principal.</summary>
    /// <param name="connectionString">The Orders connection to read through.</param>
    /// <param name="issuer">The exact trusted admin issuer.</param>
    /// <param name="subject">The immutable staff subject.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The committed tenant and permission pairs ordered deterministically.</returns>
    public static async Task<IReadOnlyList<(string TenantId, string Permission)>> ListAsync(
        string connectionString,
        string issuer,
        string subject,
        CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = """SELECT "TenantId", "Permission" FROM orders_authorization."StaffGrants" WHERE "Issuer" = $1 AND "Subject" = $2 ORDER BY "TenantId", "Permission" """;
        _ = command.Parameters.AddWithValue(issuer);
        _ = command.Parameters.AddWithValue(subject);
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var readerLifetime = reader.ConfigureAwait(false);
        var rows = new List<(string TenantId, string Permission)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        return rows;
    }

    /// <summary>Asserts the committed synthetic grant rows match the expected set for one principal.</summary>
    /// <param name="connectionString">The Orders connection to read through.</param>
    /// <param name="issuer">The exact trusted admin issuer.</param>
    /// <param name="subject">The immutable staff subject.</param>
    /// <param name="expected">The expected tenant and permission pairs.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The verification task.</returns>
    public static async Task AssertGrantsAsync(
        string connectionString,
        string issuer,
        string subject,
        IReadOnlyList<(string TenantId, string Permission)> expected,
        CancellationToken cancellationToken)
    {
        var actual = await ListAsync(connectionString, issuer, subject, cancellationToken).ConfigureAwait(false);
        actual.ToArray().ShouldBe(
            [.. expected.OrderBy(static item => item.TenantId, StringComparer.Ordinal).ThenBy(static item => item.Permission, StringComparer.Ordinal)],
            "committed grants must match the approved synthetic roster");
    }

    private static async Task<object?> ExecuteScalarAsync(
        string connectionString,
        string sql,
        CancellationToken cancellationToken,
        params object[] parameters)
    {
        var connection = new NpgsqlConnection(connectionString);
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
#pragma warning disable CA2100 // Callers pass fixed operator-procedure SQL; values are always bound parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        foreach (var parameter in parameters)
        {
            _ = command.Parameters.AddWithValue(parameter);
        }

        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }
}
