using Commerce.IntegrationTests.Infrastructure;
using Npgsql;
using Shouldly;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves both real hosts start and restart on migrated databases with restricted, non-owner logins that cannot perform DDL.</summary>
/// <param name="keycloak">The shared disposable identity provider used for the real private hosts.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceRestrictedLoginTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Restricted runtime logins start and restart both hosts without catalog or migration-history drift.</summary>
    /// <returns>The restricted startup and restart assertion task.</returns>
    [Fact]
    public async Task RestrictedRuntimeLoginsStartAndRestartWithoutDdlOrSchemaDrift()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartDependenciesAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await stack.ProvisionStoresAsync(cancellationToken).ConfigureAwait(true);
        var orders = await CommerceRuntimeStore.CreateAsync(stack.Postgres.Orders, cancellationToken).ConfigureAwait(true);
        var licensing = await CommerceRuntimeStore.CreateAsync(stack.Postgres.Licensing, cancellationToken).ConfigureAwait(true);
        await stack.StartOrdersHostAsync(cancellationToken, orders.Connection).ConfigureAwait(true);
        await stack.StartLicensingHostAsync(cancellationToken, licensing.Connection).ConfigureAwait(true);
        await orders.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await licensing.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await stack.Orders.RestartAsync(cancellationToken).ConfigureAwait(true);
        await stack.Licensing.RestartAsync(cancellationToken).ConfigureAwait(true);
        await orders.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await licensing.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>The Orders runtime login can read assignments but cannot assign, revoke or read the audit trail.</summary>
    /// <returns>The grant privilege assertion task.</returns>
    [Fact]
    public async Task RuntimeLoginCanReadStaffGrantsButCannotAssignOrRevokeThem()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartDependenciesAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await stack.ProvisionStoresAsync(cancellationToken).ConfigureAwait(true);
        var runtime = stack.Postgres.OrdersRuntimeConnection;
        var owner = stack.Postgres.Orders.ConnectionString;
        var grants = await Db.ScalarAsync(runtime, "SELECT count(*) FROM orders_authorization.\"StaffGrants\"", cancellationToken).ConfigureAwait(true);
        grants.ShouldBe(12);
        var audit = await Db.ScalarAsync(owner, "SELECT count(*) FROM orders_authorization.\"StaffGrantAudit\"", cancellationToken).ConfigureAwait(true);
        audit.ShouldBe(12);
        var readAudit = await Should.ThrowAsync<PostgresException>(() => Db.ScalarAsync(runtime, "SELECT count(*) FROM orders_authorization.\"StaffGrantAudit\"", cancellationToken)).ConfigureAwait(true);
        readAudit.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);

        string[] denied =
        [
            """INSERT INTO orders_authorization."StaffGrants" ("Issuer","Subject","TenantId","Permission") VALUES ('issuer','subject','00000000-0000-4000-8000-000000000001','CommerceOrdersRead')""",
            """UPDATE orders_authorization."StaffGrants" SET "Permission" = 'CommerceOrdersRead' WHERE false""",
            """DELETE FROM orders_authorization."StaffGrants" WHERE false""",
            """INSERT INTO orders_authorization."StaffGrantAudit" ("Actor","Reason","Action","Issuer","Subject","TenantId","Permission") VALUES ('actor','reason','grant','issuer','subject','00000000-0000-4000-8000-000000000001','CommerceOrdersRead')""",
            "SELECT orders_authorization.grant_staff_permission('actor','reason','issuer','subject','00000000-0000-4000-8000-000000000001','CommerceOrdersRead')",
            "SELECT orders_authorization.revoke_staff_permission('actor','reason','issuer','subject','00000000-0000-4000-8000-000000000001','CommerceOrdersRead')",
            "SELECT orders_authorization.revoke_staff_subject('actor','reason','issuer','subject')",
            """CREATE TABLE orders_authorization."Denied" ("Id" integer)""",
            """DROP TABLE orders_authorization."StaffGrants" """,
        ];
        foreach (var sql in denied)
        {
            var error = await Should.ThrowAsync<PostgresException>(() => Db.ExecuteAsync(runtime, sql, cancellationToken)).ConfigureAwait(true);
            error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege, sql);
        }

        (await Db.ScalarAsync(owner, "SELECT count(*) FROM orders_authorization.\"StaffGrants\"", cancellationToken).ConfigureAwait(true)).ShouldBe(grants);
        (await Db.ScalarAsync(owner, "SELECT count(*) FROM orders_authorization.\"StaffGrantAudit\"", cancellationToken).ConfigureAwait(true)).ShouldBe(audit);
    }
}
