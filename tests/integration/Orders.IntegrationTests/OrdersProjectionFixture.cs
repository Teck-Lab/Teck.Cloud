using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Shares two settled active Orders checkouts across the serial projection matrix; each case restores the sampled row.</summary>
/// <param name="keycloak">Collection-owned identity provider.</param>
public sealed class OrdersProjectionFixture(CommerceKeycloakFixture keycloak) : IAsyncLifetime
{
    private OrdersHarness? _harness;

    internal OrdersHarness Harness => _harness ?? throw new InvalidOperationException("Projection fixture is not initialized.");

    internal Checkout Checkout { get; private set; } = null!;

    internal Checkout SiblingCheckout { get; private set; } = null!;

    internal Guid TenantId => keycloak.TenantOneId;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        _harness = await OrdersHarness.StartAsync(keycloak, ct).ConfigureAwait(false);
        try
        {
            using var http = Harness.Http();
            var customer = await TokenAsync(ct).ConfigureAwait(false);
            var staff = await Harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(false);
            Checkout = await OrdersFlow.ActivateAsync(Harness, http, http, keycloak.CustomerA, customer, staff, "shared", [], ct).ConfigureAwait(false);
            SiblingCheckout = await OrdersFlow.ActivateAsync(Harness, http, http, keycloak.CustomerA, customer, staff, "shared", [], ct).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, Harness).ConfigureAwait(false);
            _harness = null;
            throw;
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => CommerceFixtureCleanup.DisposeAsync(_harness);

    internal Task<string> TokenAsync(CancellationToken ct) => Harness.CustomerTokenAsync(keycloak.CustomerA, ct);

    internal Task<int> SetGenerationAsync(int generation, CancellationToken ct) => Db.ExecuteAsync(
        Harness.Postgres.Orders.ConnectionString,
        """UPDATE orders."Orders" SET "DesiredRevision" = $2, "AppliedDesiredRevision" = $2 WHERE "Id" = $1""",
        ct,
        Checkout.OrderId,
        generation);

    internal Task<int> AdvanceProjectionAsync(CancellationToken ct) => Db.ExecuteAsync(
        Harness.Postgres.Orders.ConnectionString,
        """UPDATE orders."Orders" SET "DesiredRevision" = 8, "AppliedDesiredRevision" = 8, "Revision" = "Revision" + 1, "UpdatedOn" = now() WHERE "Id" = $1""",
        ct,
        Checkout.OrderId);

    internal Task<long> ReadRevisionAsync(CancellationToken ct) => Db.ScalarAsync(
        Harness.Postgres.Orders.ConnectionString,
        """SELECT "Revision" FROM orders."Orders" WHERE "Id" = $1""",
        ct,
        Checkout.OrderId);

    internal Task<int> SetSubjectAsync(string subject, CancellationToken ct) => Db.ExecuteAsync(
        Harness.Postgres.Orders.ConnectionString,
        """UPDATE orders."Orders" SET "SubjectId" = $2 WHERE "Id" = $1""",
        ct,
        Checkout.OrderId,
        subject);

    internal Task<int> SetDesiredEnabledAsync(bool enabled, CancellationToken ct) => Db.ExecuteAsync(
        Harness.Postgres.Orders.ConnectionString,
        """UPDATE orders."Orders" SET "DesiredEnabled" = $2 WHERE "Id" = $1""",
        ct,
        Checkout.OrderId,
        enabled);

    internal Task<int> RefreshNonactiveProjectionAsync(DateTimeOffset updatedAt, CancellationToken ct) => Db.ExecuteAsync(
        Harness.Postgres.Orders.ConnectionString,
        """UPDATE orders."Orders" SET "DesiredEnabled" = FALSE, "Revision" = "Revision" + 1, "UpdatedOn" = $2 WHERE "Id" = $1""",
        ct,
        Checkout.OrderId,
        updatedAt);

    internal Task<int> RestoreSubjectAsync(CancellationToken ct) => SetSubjectAsync(keycloak.CustomerA.SubjectId, ct);
}
