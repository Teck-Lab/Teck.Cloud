using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Kiota.Abstractions;
using Npgsql;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

#pragma warning disable CA1707 // These names distinguish the Orders-owned witnesses in the extraction inventory.
#pragma warning disable MA0051, MA0136 // Discovery matrices read as one ordered witness; multiline seed SQL intentionally spans lines.

namespace Orders.IntegrationTests;

/// <summary>Exercises Keycloak-authorized organization discovery, workspaces, lookup and the effective work queue.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <param name="databases">Suite servers with private per-test databases, cache and queues.</param>
public sealed class OrdersWorkspaceQueueTests(CommerceKeycloakFixture keycloak, OrdersDatabaseFixture databases) : IClassFixture<OrdersDatabaseFixture>
{
    /// <summary>Keycloak readers can discover organizations beyond the first directory page without assignment.</summary>
    /// <returns>The organization pagination assertion task.</returns>
    [Fact]
    public async Task DiscoveryReadsEveryKeycloakPage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct, databases).ConfigureAwait(true);
        using var http = harness.Http();
        var prefix = "directory-" + Guid.NewGuid().ToString("N");
        var ids = new List<Guid>();
        try
        {
            for (var index = 0; index < 51; index++)
            {
                var name = prefix + "-" + index.ToString("D2", CultureInfo.InvariantCulture);
                ids.Add(await keycloak.CreateDisposableOrganizationAsync(name, name, enabled: true, ct).ConfigureAwait(true));
            }

            var reader = await harness.AdminTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);
            var result = await http.GetAsync("/v1/admin/commerce/organizations?limit=100&name=" + prefix, reader, ct).ConfigureAwait(true);
            result.Status.ShouldBe(HttpStatusCode.OK, result.Body);
            result.Json()["items"]!.AsArray().Select(item => item!["tenantId"]!.GetValue<Guid>()).ShouldBe(ids);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (var id in ids)
            {
                await keycloak.DeleteDisposableOrganizationAsync(id, cleanup.Token).ConfigureAwait(true);
            }
        }
    }

    /// <summary>Long matching names keep continuations inside the public cursor limit without losing a page.</summary>
    /// <returns>The continuation bound assertion task.</returns>
    [Fact]
    public async Task DiscoverySearchKeepsLongNameContinuationWithinContract()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await OrdersHarness.StartAsync(keycloak, ct, databases).ConfigureAwait(true);
        using var http = harness.Http();
        var query = "Long" + new string('Q', 96);
        var firstName = query + " A" + new string('a', 98);
        var secondName = query + " B" + new string('b', 98);
        var firstId = Guid.Empty;
        var secondId = Guid.Empty;
        var firstAlias = string.Empty;
        try
        {
            firstAlias = "long-one-" + Guid.NewGuid().ToString("N");
            firstId = await keycloak.CreateDisposableOrganizationAsync(
                firstAlias, firstName, enabled: true, ct).ConfigureAwait(true);
            secondId = await keycloak.CreateDisposableOrganizationAsync(
                "long-two-" + Guid.NewGuid().ToString("N"), secondName, enabled: true, ct).ConfigureAwait(true);
            var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
            var first = await http.GetAsync(
                "/v1/admin/commerce/organizations?limit=1&name=" + Uri.EscapeDataString(query),
                staff,
                ct).ConfigureAwait(true);
            first.Status.ShouldBe(HttpStatusCode.OK, first.Body);
            var firstItem = first.Json()["items"]!.AsArray().ShouldHaveSingleItem();
            firstItem!["tenantId"]!.GetValue<string>().ShouldBe(firstId.ToString("D"));
            firstItem["displayName"]!.GetValue<string>().ShouldBe(firstName);
            var cursor = first.Json()["nextCursor"]!.GetValue<string>();
            cursor.Length.ShouldBeLessThanOrEqualTo(512);

            var second = await http.GetAsync(
                "/v1/admin/commerce/organizations?limit=1&name=" + Uri.EscapeDataString(query) + "&cursor=" + Uri.EscapeDataString(cursor),
                staff,
                ct).ConfigureAwait(true);
            second.Status.ShouldBe(HttpStatusCode.OK, second.Body);
            second.Json()["nextCursor"].ShouldBeNull();
            var secondItem = second.Json()["items"]!.AsArray().ShouldHaveSingleItem();
            secondItem!["tenantId"]!.GetValue<string>().ShouldBe(secondId.ToString("D"));
            secondItem["displayName"]!.GetValue<string>().ShouldBe(secondName);

            var renamedPage = await http.GetAsync(
                "/v1/admin/commerce/organizations?limit=1&name=" + Uri.EscapeDataString(query),
                staff,
                ct).ConfigureAwait(true);
            renamedPage.Status.ShouldBe(HttpStatusCode.OK, renamedPage.Body);
            var renamedCursor = renamedPage.Json()["nextCursor"]!.GetValue<string>();
            await keycloak.RenameDisposableOrganizationAsync(
                firstId,
                firstAlias,
                query + " Z" + new string('z', 98),
                enabled: true,
                ct).ConfigureAwait(true);
            var rejected = await http.GetAsync(
                "/v1/admin/commerce/organizations?limit=1&name=" + Uri.EscapeDataString(query) + "&cursor=" + Uri.EscapeDataString(renamedCursor),
                staff,
                ct).ConfigureAwait(true);
            rejected.Status.ShouldBe(HttpStatusCode.BadRequest, rejected.Body);
            rejected.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (firstId != Guid.Empty)
            {
                await keycloak.DeleteDisposableOrganizationAsync(firstId, cleanup.Token).ConfigureAwait(true);
            }

            if (secondId != Guid.Empty)
            {
                await keycloak.DeleteDisposableOrganizationAsync(secondId, cleanup.Token).ConfigureAwait(true);
            }
        }
    }

    /// <summary>Search, workspace and exact lookup honor active organizations, stable paging and exact scope.</summary>
    /// <returns>The discovery matrix assertion task.</returns>
    [Fact]
    public async Task DiscoverySearchWorkspaceAndLookupRespectTenantBoundaries()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock(DateTimeOffset.UtcNow.AddMinutes(2));
        await using var harness = await OrdersHarness.StartWithClockAsync(keycloak, clock, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        using var http = harness.Http();
        var template = await CreateOrderAsync(harness, http, ct).ConfigureAwait(true);
        var templateCreatedAt = DateTimeOffset.Parse(
            template.Order["createdAt"]!.GetValue<string>(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var tenantOne = keycloak.TenantOneId.ToString("D");
        var tenantTwo = keycloak.TenantTwoId.ToString("D");
        var now = clock.GetUtcNow();
        var recentIds = new List<Guid>();
        for (var index = 1; index <= 11; index++)
        {
            recentIds.Add(await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, templateCreatedAt.AddMinutes(-index), ct).ConfigureAwait(true));
        }

        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var (search, searchWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/organizations?name=CoMmErCe%20TeNaNt", body: null, ct).ConfigureAwait(true);
        search.Status.ShouldBe(HttpStatusCode.OK, search.Body);
        var searchItems = search.Json()["items"]!.AsArray();
        searchItems.Count.ShouldBe(2);
        searchItems[0]!["tenantId"]!.GetValue<string>().ShouldBe(tenantOne);
        searchItems[0]!["displayName"]!.GetValue<string>().ShouldBe("Commerce tenant one");
        searchItems[1]!["tenantId"]!.GetValue<string>().ShouldBe(tenantTwo);
        searchItems[1]!["displayName"]!.GetValue<string>().ShouldBe("Commerce tenant two");
        searchWork.Commands.ShouldBeEmpty();

        var (trimmed, _) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/organizations?name=%20CoMmErCe%20TeNaNt%20", body: null, ct).ConfigureAwait(true);
        trimmed.Status.ShouldBe(HttpStatusCode.OK, trimmed.Body);
        trimmed.Json()["items"]!.AsArray().Count.ShouldBe(2);
        foreach (var (invalid, expectedField) in new (string Query, string? Field)[]
        {
            ("name=a", "name"),
            ("name=%20a%20", "name"),
            ("name=", "name"),
            ("name=Commerce&limit=0", "limit"),
            ("name=Commerce&limit=101", "limit"),
            ("name=Commerce&limit=abc", null),
        })
        {
            var response = await http.GetAsync("/v1/admin/commerce/organizations?" + invalid, staff, ct).ConfigureAwait(true);
            response.Status.ShouldBe(HttpStatusCode.BadRequest, invalid + ": " + response.Body);
            response.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
            if (expectedField is not null)
            {
                ProblemFields(response).Contains(expectedField, StringComparer.Ordinal).ShouldBeTrue(invalid + " must map " + expectedField);
            }
        }

        var malformedLookup = await http.GetAsync("/v1/admin/commerce/order-lookup/not-a-uuid", staff, ct).ConfigureAwait(true);
        malformedLookup.Status.ShouldBe(HttpStatusCode.BadRequest, malformedLookup.Body);
        malformedLookup.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        ProblemFields(malformedLookup).Contains("orderId", StringComparer.Ordinal).ShouldBeTrue("malformed lookup must map orderId");

        var first = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1", staff, ct).ConfigureAwait(true);
        first.Status.ShouldBe(HttpStatusCode.OK, first.Body);
        var firstCursor = first.Json()["nextCursor"]!.GetValue<string>();
        first.Json()["items"]!.AsArray().Single()!["tenantId"]!.GetValue<string>().ShouldBe(tenantOne);
        var second = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1&cursor=" + Uri.EscapeDataString(firstCursor), staff, ct).ConfigureAwait(true);
        second.Status.ShouldBe(HttpStatusCode.OK, second.Body);
        second.Json()["nextCursor"].ShouldBeNull();
        second.Json()["items"]!.AsArray().Single()!["tenantId"]!.GetValue<string>().ShouldBe(tenantTwo);

        var workspaceOne = await http.GetAsync("/v1/admin/commerce/tenants/" + tenantOne + "/workspace", staff, ct).ConfigureAwait(true);
        workspaceOne.Status.ShouldBe(HttpStatusCode.OK, workspaceOne.Body);
        var workspaceOneJson = workspaceOne.Json();
        workspaceOneJson["organization"]!["tenantId"]!.GetValue<string>().ShouldBe(tenantOne);
        workspaceOneJson["organization"]!["displayName"]!.GetValue<string>().ShouldBe("Commerce tenant one");
        var recent = workspaceOneJson["recentOrders"]!.AsArray();
        recent.Count.ShouldBe(10);
        var expectedRecent = new[] { template.OrderId }.Concat(recentIds.Take(9)).ToArray();
        recent.Select(item => item!["orderId"]!.GetValue<Guid>()).ShouldBe(expectedRecent);
        foreach (var item in recent)
        {
            item!.AsObject().Select(pair => pair.Key).ShouldBe(["orderId", "subscriptionId", "status", "createdAt", "fulfillmentStatus"]);
            item["createdAt"]!.GetValue<string>().ShouldEndWith("Z");
        }

        var workspaceTwo = await http.GetAsync("/v1/admin/commerce/tenants/" + tenantTwo + "/workspace", staff, ct).ConfigureAwait(true);
        workspaceTwo.Status.ShouldBe(HttpStatusCode.OK, workspaceTwo.Body);
        workspaceTwo.Json()["organization"]!["tenantId"]!.GetValue<string>().ShouldBe(tenantTwo);
        workspaceTwo.Json()["organization"]!["displayName"]!.GetValue<string>().ShouldBe("Commerce tenant two");
        workspaceTwo.Json()["recentOrders"]!.AsArray().ShouldBeEmpty();

        var lookup = await http.GetAsync("/v1/admin/commerce/order-lookup/" + template.OrderId.ToString("D"), staff, ct).ConfigureAwait(true);
        lookup.Status.ShouldBe(HttpStatusCode.OK, lookup.Body);
        lookup.Json()["tenantId"]!.GetValue<string>().ShouldBe(tenantOne);
        lookup.Json()["displayName"]!.GetValue<string>().ShouldBe("Commerce tenant one");
        lookup.Json().AsObject().Select(pair => pair.Key).ShouldBe(["tenantId", "displayName"]);

        var tenantTwoOrder = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantTwoId, id: null, now.AddHours(-1), ct).ConfigureAwait(true);
        var lookupTwo = await http.GetAsync("/v1/admin/commerce/order-lookup/" + tenantTwoOrder.ToString("D"), staff, ct).ConfigureAwait(true);
        lookupTwo.Status.ShouldBe(HttpStatusCode.OK, lookupTwo.Body);
        lookupTwo.Json()["tenantId"]!.GetValue<string>().ShouldBe(tenantTwo);

        var uppercaseTenant = tenantOne.ToUpperInvariant();
        foreach (var path in new[]
        {
            "/v1/admin/commerce/tenants/" + uppercaseTenant + "/workspace",
            "/v1/admin/commerce/tenants/" + uppercaseTenant + "/catalog",
            "/v1/admin/commerce/tenants/" + uppercaseTenant + "/orders",
            "/v1/admin/commerce/tenants/" + uppercaseTenant + "/orders/" + template.OrderId.ToString("D"),
        })
        {
            var (rejected, work) = await harness.Store.ObserveHttpAsync(http, staff, path, body: null, ct).ConfigureAwait(true);
            rejected.Status.ShouldBe(HttpStatusCode.BadRequest, path + ": " + rejected.Body);
            rejected.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
            work.DirectoryCalls.ShouldBe(0, path);
            work.Commands.ShouldBeEmpty(path);
        }

        var (rejectedDecision, decisionWork) = await harness.Store.ObserveHttpAsync(
            http,
            staff,
            "/v1/admin/commerce/tenants/" + uppercaseTenant + "/orders/" + template.OrderId.ToString("D") + "/decision",
            new JsonObject { ["decision"] = "approve", ["reason"] = "uppercase-route", ["expectedRevision"] = 1 },
            ct).ConfigureAwait(true);
        rejectedDecision.Status.ShouldBe(HttpStatusCode.BadRequest, rejectedDecision.Body);
        rejectedDecision.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        decisionWork.DirectoryCalls.ShouldBe(0);
        decisionWork.Commands.ShouldBeEmpty();

        var unknown = await http.GetAsync("/v1/admin/commerce/order-lookup/" + Guid.NewGuid().ToString("D"), staff, ct).ConfigureAwait(true);
        unknown.Status.ShouldBe(HttpStatusCode.NotFound, unknown.Body);
        unknown.Code().ShouldBe(CommerceErrorCodes.NotFound);

        var disabledAlias = "disabled-" + Guid.NewGuid().ToString("N");
        var disabledName = "Disabled " + disabledAlias;
        var disabled = await keycloak.CreateDisposableOrganizationAsync(disabledAlias, disabledName, enabled: false, ct).ConfigureAwait(true);
        try
        {
            var afterDisabled = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
            var disabledSearch = await http.GetAsync("/v1/admin/commerce/organizations?name=Disabled", afterDisabled, ct).ConfigureAwait(true);
            disabledSearch.Status.ShouldBe(HttpStatusCode.OK, disabledSearch.Body);
            disabledSearch.Json()["items"]!.AsArray().ShouldBeEmpty();
            var direct = await http.GetAsync("/v1/admin/commerce/tenants/" + disabled.ToString("D") + "/workspace", afterDisabled, ct).ConfigureAwait(true);
            direct.Status.ShouldBe(HttpStatusCode.Forbidden, direct.Body);
            direct.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        }
        finally
        {
            await keycloak.DeleteDisposableOrganizationAsync(disabled, ct).ConfigureAwait(true);
        }
    }

    /// <summary>Queue SQL applies effective status, age bounds and stable global ties, and rejects altered, cross-context or expired cursors.</summary>
    /// <returns>The effective queue assertion task.</returns>
    [Fact]
    public async Task WorkQueueClassifiesEffectiveStatesAgeBoundsTiesAndPaging()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock(DateTimeOffset.UtcNow.AddMinutes(2));
        await using var harness = await OrdersHarness.StartWithClockAsync(keycloak, clock, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        using var http = harness.Http();
        var template = await CreateOrderAsync(harness, http, ct).ConfigureAwait(true);
        var connection = harness.Postgres.Orders.ConnectionString;
        var now = clock.GetUtcNow();
        var sharedPlacement = CommerceTestConfiguration.SharedPlacementId.ToString("D");

        var awaiting24 = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-24), ct).ConfigureAwait(true);
        var awaiting25 = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-25), ct).ConfigureAwait(true);
        var noEvidence = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-20), ct).ConfigureAwait(true);
        var terminal = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-2), ct).ConfigureAwait(true);
        var retryable = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-24).AddMinutes(-59), ct).ConfigureAwait(true);
        var superseded = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-24).AddMinutes(-58), ct).ConfigureAwait(true);
        var active = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-40), ct).ConfigureAwait(true);
        var expiredProof = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-41), ct).ConfigureAwait(true);
        var grantPending = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-42), ct).ConfigureAwait(true);
        var rejected = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-50), ct).ConfigureAwait(true);
        var unpaid = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, id: null, now.AddHours(-48), ct).ConfigureAwait(true);
        var tieOne = OrderedId(2);
        var tieTwo = OrderedId(1);
        var tieThree = OrderedId(3);
        var tieFour = OrderedId(4);
        _ = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, tieOne, now.AddHours(-10), ct).ConfigureAwait(true);
        _ = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantTwoId, tieTwo, now.AddHours(-10), ct).ConfigureAwait(true);
        _ = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, tieFour, now.AddHours(-11), ct).ConfigureAwait(true);
        _ = await CloneOrderAsync(harness, template.OrderId, keycloak.TenantOneId, tieThree, now.AddHours(-11), ct).ConfigureAwait(true);

        _ = await ApproveAsync(harness, noEvidence, now, ct).ConfigureAwait(true);
        _ = await TerminalFailureAsync(harness, terminal, now, sharedPlacement, ct).ConfigureAwait(true);
        _ = await RetryableFailureAsync(harness, retryable, now, sharedPlacement, ct).ConfigureAwait(true);
        _ = await SupersededFailureAsync(harness, superseded, now, sharedPlacement, ct).ConfigureAwait(true);
        (await ActiveOrderAsync(harness, active, now, clock, sharedPlacement, ct).ConfigureAwait(true)).ShouldBe(1);
        _ = await ExpiredProofAsync(harness, expiredProof, now, clock, sharedPlacement, ct).ConfigureAwait(true);
        _ = await GrantPendingAsync(harness, grantPending, now, clock, sharedPlacement, ct).ConfigureAwait(true);
        _ = await Db.ExecuteAsync(connection, """UPDATE orders."Orders" SET "ApprovalStatus" = 3 WHERE "Id" = $1""", ct, rejected).ConfigureAwait(true);
        _ = await Db.ExecuteAsync(connection, """UPDATE orders."Orders" SET "PaymentStatus" = 1, "PaidThrough" = NULL WHERE "Id" = $1""", ct, unpaid).ConfigureAwait(true);
        _ = await Db.ExecuteAsync(connection, """UPDATE orders."Orders" SET "ApprovalStatus" = 2 WHERE "Id" IN ($1, $2)""", ct, tieThree, tieFour).ConfigureAwait(true);

        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var activeDetail = await http.GetAsync(OrdersFlow.AdminPath(keycloak.TenantOneId, active), staff, ct).ConfigureAwait(true);
        activeDetail.Status.ShouldBe(HttpStatusCode.OK, activeDetail.Body);
        activeDetail.Json()["status"]!.GetValue<string>().ShouldBe("active", activeDetail.Body);
        var (all, allWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/order-work-queue?limit=100", body: null, ct).ConfigureAwait(true);
        all.Status.ShouldBe(HttpStatusCode.OK, all.Body);
        var rows = all.Json()["items"]!.AsArray();
        var expected = new (Guid Id, string QueueStatus, string Status, string? Fulfillment)[]
        {
            (terminal, "activation_failed", "failed", "failed"),
            (tieTwo, "awaiting_approval", "pendingApproval", "awaitingEvidence"),
            (tieOne, "awaiting_approval", "pendingApproval", "awaitingEvidence"),
            (tieThree, "paid_not_ready", "pendingReadiness", "awaitingEvidence"),
            (tieFour, "paid_not_ready", "pendingReadiness", "awaitingEvidence"),
            (noEvidence, "paid_not_ready", "pendingReadiness", "awaitingEvidence"),
            (awaiting24, "awaiting_approval", "pendingApproval", "awaitingEvidence"),
            (superseded, "paid_not_ready", "pendingReadiness", "verifying"),
            (retryable, "paid_not_ready", "pendingReadiness", "verifying"),
            (awaiting25, "awaiting_approval", "pendingApproval", "awaitingEvidence"),
            (expiredProof, "paid_not_ready", "pendingReadiness", "verifying"),
            (grantPending, "paid_not_ready", "pendingReadiness", "ready"),
        };
        rows.Select(row => row!["order"]!["orderId"]!.GetValue<Guid>()).ShouldBe(expected.Select(item => item.Id), all.Body);
        rows.Select(row => row!["queueStatus"]!.GetValue<string>()).ShouldBe(expected.Select(item => item.QueueStatus));
        rows.Select(row => row!["order"]!["status"]!.GetValue<string>()).ShouldBe(expected.Select(item => item.Status));
        rows.Select(row => row!["order"]!["fulfillmentStatus"]!.GetValue<string>()).ShouldBe(expected.Select(item => item.Fulfillment));
        foreach (var row in rows)
        {
            row!.AsObject().Select(pair => pair.Key).ShouldBe(["organization", "order", "queueStatus"]);
            row["organization"]!.AsObject().Select(pair => pair.Key).ShouldBe(["tenantId", "displayName"]);
            row["order"]!.AsObject().Select(pair => pair.Key).ShouldBe(["orderId", "subscriptionId", "status", "createdAt", "fulfillmentStatus"]);
            row["order"]!["createdAt"]!.GetValue<string>().ShouldEndWith("Z");
            row.ToJsonString().ShouldNotContain("audit", Case.Insensitive);
            row.ToJsonString().ShouldNotContain("license", Case.Insensitive);
            row.ToJsonString().ShouldNotContain("evidenceReference", Case.Insensitive);
            row.ToJsonString().ShouldNotContain("placementId", Case.Insensitive);
        }

        foreach (var (id, _, status, fulfillment) in expected)
        {
            var tenant = id == tieTwo ? keycloak.TenantTwoId : keycloak.TenantOneId;
            var detail = await http.GetAsync(OrdersFlow.AdminPath(tenant, id), staff, ct).ConfigureAwait(true);
            detail.Status.ShouldBe(HttpStatusCode.OK, id + ": " + detail.Body);
            var order = detail.Json();
            order["status"]!.GetValue<string>().ShouldBe(status);
            order["fulfillment"]!["status"]!.GetValue<string>().ShouldBe(fulfillment);
        }

        var orderReads = allWork.Commands.Where(command => command.ReadContext && command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal)).ToArray();
        orderReads.Length.ShouldBeGreaterThanOrEqualTo(2);
        orderReads.ShouldAllBe(command => command.CommandText.Contains("\"CreatedAt\"", StringComparison.Ordinal)
            && command.CommandText.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase)
            && (command.CommandText.Contains("LIMIT 101", StringComparison.OrdinalIgnoreCase) || command.ParameterValues.Contains("101", StringComparer.Ordinal)));

        var exact24 = await http.GetAsync("/v1/admin/commerce/order-work-queue?status=awaiting_approval&minAgeHours=24&maxAgeHours=24&limit=100", staff, ct).ConfigureAwait(true);
        exact24.Status.ShouldBe(HttpStatusCode.OK, exact24.Body);
        exact24.Json()["items"]!.AsArray().Select(row => row!["order"]!["orderId"]!.GetValue<Guid>()).ShouldBe([awaiting24]);
        var exact25 = await http.GetAsync("/v1/admin/commerce/order-work-queue?status=awaiting_approval&minAgeHours=25&maxAgeHours=25&limit=100", staff, ct).ConfigureAwait(true);
        exact25.Status.ShouldBe(HttpStatusCode.OK, exact25.Body);
        exact25.Json()["items"]!.AsArray().Select(row => row!["order"]!["orderId"]!.GetValue<Guid>()).ShouldBe([awaiting25]);
        var max23 = await http.GetAsync("/v1/admin/commerce/order-work-queue?status=awaiting_approval&maxAgeHours=23&limit=100", staff, ct).ConfigureAwait(true);
        max23.Status.ShouldBe(HttpStatusCode.OK, max23.Body);
        max23.Json()["items"]!.AsArray().Select(row => row!["order"]!["orderId"]!.GetValue<Guid>()).ShouldBe([tieTwo, tieOne]);
        foreach (var (invalid, expectedField) in new (string Query, string? Field)[]
        {
            ("minAgeHours=25&maxAgeHours=24", "minAgeHours"),
            ("status=pendingPayment", "status"),
            ("status=active", "status"),
            ("minAgeHours=-1", "minAgeHours"),
            ("minAgeHours=8761", "minAgeHours"),
            ("maxAgeHours=abc", null),
            ("minAgeHours=1&minAgeHours=2", null),
            ("limit=0", "limit"),
            ("limit=101", "limit"),
        })
        {
            var response = await http.GetAsync("/v1/admin/commerce/order-work-queue?" + invalid, staff, ct).ConfigureAwait(true);
            response.Status.ShouldBe(HttpStatusCode.BadRequest, invalid + ": " + response.Body);
            response.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
            if (expectedField is not null)
            {
                ProblemFields(response).Contains(expectedField, StringComparer.Ordinal).ShouldBeTrue(invalid + " must map " + expectedField);
            }
        }

        var page1 = await http.GetAsync("/v1/admin/commerce/order-work-queue?status=paid_not_ready&minAgeHours=24&maxAgeHours=24&limit=1", staff, ct).ConfigureAwait(true);
        page1.Status.ShouldBe(HttpStatusCode.OK, page1.Body);
        page1.Json()["items"]!.AsArray().Single()!["order"]!["orderId"]!.GetValue<Guid>().ShouldBe(superseded);
        var queueCursor = page1.Json()["nextCursor"]!.GetValue<string>();
        queueCursor.ShouldNotBeNullOrWhiteSpace();
        clock.Advance(TimeSpan.FromMinutes(2));
        var page2 = await http.GetAsync("/v1/admin/commerce/order-work-queue?status=paid_not_ready&minAgeHours=24&maxAgeHours=24&limit=1&cursor=" + Uri.EscapeDataString(queueCursor), staff, ct).ConfigureAwait(true);
        page2.Status.ShouldBe(HttpStatusCode.OK, page2.Body);
        page2.Json()["nextCursor"].ShouldBeNull();
        page2.Json()["items"]!.AsArray().Single()!["order"]!["orderId"]!.GetValue<Guid>().ShouldBe(retryable);

        var searchPage = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1", staff, ct).ConfigureAwait(true);
        searchPage.Status.ShouldBe(HttpStatusCode.OK, searchPage.Body);
        var searchCursor = searchPage.Json()["nextCursor"]!.GetValue<string>();
        var altered = (searchCursor[0] == 'A' ? "B" : "A") + searchCursor[1..];
        foreach (var (path, bodyMessage) in new[]
        {
            ("/v1/admin/commerce/organizations?name=Commerce&limit=1&cursor=" + Uri.EscapeDataString(altered), "altered"),
            ("/v1/admin/commerce/order-work-queue?cursor=" + Uri.EscapeDataString(searchCursor), "cross-operation"),
            ("/v1/admin/commerce/order-work-queue?status=awaiting_approval&minAgeHours=24&maxAgeHours=24&limit=1&cursor=" + Uri.EscapeDataString(queueCursor), "changed-filter"),
        })
        {
            var badCursor = await http.GetAsync(path, staff, ct).ConfigureAwait(true);
            badCursor.Status.ShouldBe(HttpStatusCode.BadRequest, bodyMessage + ": " + badCursor.Body);
            badCursor.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        }

        var readOnly = await harness.AdminTokenAsync(keycloak.StaffReadOnly, ct).ConfigureAwait(true);
        var crossSubject = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1&cursor=" + Uri.EscapeDataString(searchCursor), readOnly, ct).ConfigureAwait(true);
        crossSubject.Status.ShouldBe(HttpStatusCode.BadRequest, crossSubject.Body);
        crossSubject.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
        var readOnlySearch = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1", readOnly, ct).ConfigureAwait(true);
        readOnlySearch.Status.ShouldBe(HttpStatusCode.OK, readOnlySearch.Body);
        var readOnlyCursor = readOnlySearch.Json()["nextCursor"]!.GetValue<string>();
        var nextPage = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1&cursor=" + Uri.EscapeDataString(readOnlyCursor), readOnly, ct).ConfigureAwait(true);
        nextPage.Status.ShouldBe(HttpStatusCode.OK, nextPage.Body);
        nextPage.Json()["items"]!.AsArray().ShouldHaveSingleItem()!["tenantId"]!.GetValue<string>().ShouldBe(keycloak.TenantTwoId.ToString("D"));

        var freshSearch = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1", staff, ct).ConfigureAwait(true);
        freshSearch.Status.ShouldBe(HttpStatusCode.OK, freshSearch.Body);
        var expiringCursor = freshSearch.Json()["nextCursor"]!.GetValue<string>();
        clock.Advance(TimeSpan.FromMinutes(16));
        var expired = await http.GetAsync("/v1/admin/commerce/organizations?name=Commerce&limit=1&cursor=" + Uri.EscapeDataString(expiringCursor), staff, ct).ConfigureAwait(true);
        expired.Status.ShouldBe(HttpStatusCode.BadRequest, expired.Body);
        expired.Code().ShouldBe(CommerceErrorCodes.InvalidRequest);
    }

    /// <summary>Discovery and workspace reads fail closed as sanitized 503 when the configured read connection is unavailable.</summary>
    /// <returns>The read-path fail-closed assertion task.</returns>
    [Fact]
    public async Task DiscoveryAndWorkspaceFailClosedWhenConfiguredReadPathUnavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new MutableClock(DateTimeOffset.UtcNow.AddMinutes(2));
        await using var harness = await OrdersHarness.StartWithClockAsync(keycloak, clock, ct, databases, backgroundWorkers: false).ConfigureAwait(true);
        using var http = harness.Http();
        var template = await CreateOrderAsync(harness, http, ct).ConfigureAwait(true);
        var primary = harness.Postgres.Orders;
        var broken = new NpgsqlConnectionStringBuilder(primary.ConnectionString)
        {
            Host = "127.0.0.1",
            Port = 1,
            Pooling = false,
            Timeout = 1,
            CommandTimeout = 1,
        }.ConnectionString;
        await harness.RestartOrdersWithReadConnectionAsync(broken, ct).ConfigureAwait(true);
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var tenantOne = keycloak.TenantOneId.ToString("D");
        var tenantTwo = keycloak.TenantTwoId.ToString("D");

        var (search, searchWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/organizations?name=Commerce", body: null, ct).ConfigureAwait(true);
        search.Status.ShouldBe(HttpStatusCode.OK, search.Body);
        search.Json()["items"]!.AsArray().Count.ShouldBe(2);
        searchWork.Commands.ShouldBeEmpty();

        var (workspace, workspaceWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/tenants/" + tenantOne + "/workspace", body: null, ct).ConfigureAwait(true);
        AssertReadUnavailable(workspace, tenantOne, tenantTwo, "Commerce tenant", template.OrderId.ToString("D"));
        workspaceWork.Commands.Where(command => command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal))
            .ShouldAllBe(command => command.Port == 1);
        workspaceWork.Commands.ShouldNotContain(command => command.Port == primary.Port && command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal));

        var (queue, queueWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/order-work-queue", body: null, ct).ConfigureAwait(true);
        AssertReadUnavailable(queue, tenantOne, tenantTwo, "Commerce tenant", template.OrderId.ToString("D"));
        queueWork.Commands.Where(command => command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal))
            .ShouldAllBe(command => command.Port == 1);
        queueWork.Commands.ShouldNotContain(command => command.Port == primary.Port && command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal));

        var (lookup, lookupWork) = await harness.Store.ObserveHttpAsync(http, staff, "/v1/admin/commerce/order-lookup/" + template.OrderId.ToString("D"), body: null, ct).ConfigureAwait(true);
        AssertReadUnavailable(lookup, tenantOne, tenantTwo, "Commerce tenant", template.OrderId.ToString("D"));
        lookupWork.Commands.Where(command => command.CommandText.Contains(OrdersStoreObserver.OrdersTable, StringComparison.Ordinal))
            .ShouldAllBe(command => command.Port == 1);
        (await Db.ScalarAsync(primary.ConnectionString, """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1""", ct, template.OrderId).ConfigureAwait(true)).ShouldBe(1);
    }

    /// <summary>Keycloak credential refusal maps to a sanitized 503 separately from caller denial and an inactive organization.</summary>
    /// <returns>The separated failure-classification assertion task.</returns>
    [Fact]
    public async Task DirectoryCredentialRefusalMapsToSanitized503SeparatelyFromCallerDenialAndInactiveOrganization()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = new ScriptedTenantDirectory();
        await using var harness = await OrdersHarness.StartWithClockAsync(
            keycloak,
            new MutableClock(DateTimeOffset.UtcNow.AddMinutes(2)),
            ct,
            databases,
            backgroundWorkers: false,
            configureServices: services =>
            {
                _ = services.RemoveAll<ITenantDirectory>();
                _ = services.AddSingleton<ITenantDirectory>(directory);
            }).ConfigureAwait(true);
        using var http = harness.Http();
        var tenantOne = keycloak.TenantOneId.ToString("D");
        var path = "/v1/admin/commerce/tenants/" + tenantOne + "/workspace";
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);

        var anonymous = await http.SendAsync(HttpMethod.Get, path, token: null, body: null, ct).ConfigureAwait(true);
        anonymous.Status.ShouldBe(HttpStatusCode.Unauthorized, anonymous.Body);
        anonymous.Code().ShouldBe(CommerceErrorCodes.Unauthenticated);
        directory.CallCount.ShouldBe(0);

        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
        {
            directory.Refuse(status);
            var refused = await http.GetAsync(path, staff, ct).ConfigureAwait(true);
            refused.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, status + ": " + refused.Body);
            refused.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
            refused.IsProblem().ShouldBeTrue();
            refused.Body.ShouldNotContain(tenantOne, Case.Insensitive);
            refused.Body.ShouldNotContain("fixture-directory-credential-refusal", Case.Insensitive);
            refused.Body.ShouldNotContain("Keycloak", Case.Insensitive);
        }

        directory.MarkInactive();
        var inactive = await http.GetAsync(path, staff, ct).ConfigureAwait(true);
        inactive.Status.ShouldBe(HttpStatusCode.Forbidden, inactive.Body);
        inactive.Code().ShouldBe(CommerceErrorCodes.Forbidden);
        directory.CallCount.ShouldBe(3);
    }

    /// <summary>The workspace HTTP deadline covers the middleware tenant check and the endpoint's workspace read under one budget.</summary>
    /// <returns>The shared HTTP deadline assertion task.</returns>
    [Fact]
    public async Task WorkspaceHttpDeadlineCoversInitialTenantCheckAndEndpointRead()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = new DelayedTenantDirectory(TimeSpan.FromSeconds(6));
        await using var harness = await OrdersHarness.StartAsync(
            keycloak,
            ct,
            databases,
            backgroundWorkers: false,
            configureServices: services =>
            {
                _ = services.RemoveAll<ITenantDirectory>();
                _ = services.AddSingleton<ITenantDirectory>(directory);
            }).ConfigureAwait(true);
        using var http = harness.Http();
        var staff = await harness.AdminTokenAsync(keycloak.StaffFull, ct).ConfigureAwait(true);
        var tenantOne = keycloak.TenantOneId.ToString("D");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(13));
        var started = Stopwatch.StartNew();
        var response = await http.GetAsync(
            "/v1/admin/commerce/tenants/" + tenantOne + "/workspace",
            staff,
            deadline.Token).ConfigureAwait(true);
        started.Stop();

        response.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, response.Body);
        response.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
        response.IsProblem().ShouldBeTrue();
        response.Body.ShouldNotContain(tenantOne);
        response.Body.ShouldNotContain("Keycloak", Case.Insensitive);
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(13));
        await directory.SecondLookupEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(true);
        directory.CallCount.ShouldBe(2);
        directory.FirstLookupToken.IsCancellationRequested.ShouldBeTrue();
        directory.SecondLookupToken.IsCancellationRequested.ShouldBeTrue();
    }

    private static string[] ProblemFields(ApiResponse response)
    {
        return response.Json()["errors"] is JsonArray errors
            ? [.. errors.Select(static error => error!["name"]!.GetValue<string>())]
            : [];
    }

    private static void AssertReadUnavailable(ApiResponse response, params string[] secrets)
    {
        response.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, response.Body);
        response.Code().ShouldBe(CommerceErrorCodes.DependencyUnavailable);
        response.IsProblem().ShouldBeTrue();
        foreach (var secret in secrets)
        {
            response.Body.ShouldNotContain(secret);
        }
    }

    private static Guid OrderedId(byte suffix) => new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, suffix);

    private static async Task<Checkout> CreateOrderAsync(OrdersHarness harness, CommerceHttp http, CancellationToken ct)
    {
        var customer = await harness.CustomerTokenAsync(harness.Keycloak.CustomerA, ct).ConfigureAwait(true);
        return await OrdersFlow.CreatePayableOrderAsync(harness, http, customer, CommerceTestConfiguration.SharedOfferId, [], ct).ConfigureAwait(true);
    }

    private static async Task<Guid> CloneOrderAsync(
        OrdersHarness harness,
        Guid templateId,
        Guid tenantId,
        Guid? id,
        DateTimeOffset createdAt,
        CancellationToken ct)
    {
        var newId = id ?? Guid.NewGuid();
        const string sql = """
WITH source AS (
    SELECT to_jsonb(o)
        || jsonb_build_object(
            'Id', $2::uuid,
            'SortKey', $2::text,
            'TenantId', $3::text,
            'SubscriptionId', $4::uuid,
            'CreatedAt', $5::timestamptz,
            'UpdatedOn', $5::timestamptz,
            'PaymentStatus', 2,
            'PaidThrough', $6::timestamptz,
            'ApprovalStatus', 1,
            'EvidenceRevision', 0,
            'EvidencePlacementId', NULL,
            'EvidenceReference', NULL,
            'EvidenceRecordedAt', NULL,
            'FulfillmentStatus', 1,
            'ProofEvidenceRevision', 0,
            'ProofPlacementId', NULL,
            'ProofObservedAt', NULL,
            'ProofFailureCode', NULL,
            'DesiredRevision', 1,
            'DesiredEnabled', false,
            'DesiredNotAfter', NULL,
            'LicenseState', 1,
            'LicenseRevision', NULL,
            'LicenseKeyId', NULL,
            'LicenseExpiresAt', NULL,
            'AppliedDesiredRevision', 0,
            'ApprovalActorId', NULL,
            'ApprovalReason', NULL,
            'ApprovalOccurredAt', NULL,
            'ProviderIdempotencyKey', 'seed-' || $2::text,
            'ProviderSubscriptionId', NULL,
            'ProviderInvoiceId', NULL,
            'ProviderChargeId', NULL,
            'ProviderPaymentIntentId', NULL,
            'ProviderAccountId', NULL,
            'CheckoutProviderSessionId', NULL,
            'CheckoutUrl', NULL,
            'CheckoutExpiresAt', NULL,
            'CheckoutSessionBoundAt', NULL,
            'CheckoutLeaseToken', NULL,
            'CheckoutLeaseUntil', NULL,
            'PaymentObservedAt', NULL
        ) AS value
    FROM orders."Orders" o
    WHERE o."Id" = $1
)
INSERT INTO orders."Orders"
SELECT * FROM jsonb_populate_record(NULL::orders."Orders", (SELECT value FROM source));
""";
        var inserted = await Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            sql,
            ct,
            templateId,
            newId,
            tenantId.ToString("D"),
            Guid.NewGuid(),
            createdAt,
            createdAt.AddDays(60)).ConfigureAwait(true);
        inserted.ShouldBe(1);
        return newId;
    }

    private static Task<int> ApproveAsync(OrdersHarness harness, Guid orderId, DateTimeOffset now, CancellationToken ct) =>
        Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            """UPDATE orders."Orders" SET "ApprovalStatus" = 2, "ApprovalActorId" = 'seed', "ApprovalReason" = 'seed', "ApprovalOccurredAt" = $2 WHERE "Id" = $1""",
            ct,
            orderId,
            now);

    private static Task<int> TerminalFailureAsync(OrdersHarness harness, Guid orderId, DateTimeOffset now, string placementId, CancellationToken ct) =>
        Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            """UPDATE orders."Orders" SET "ApprovalStatus" = 2, "ApprovalActorId" = 'seed', "ApprovalReason" = 'seed', "ApprovalOccurredAt" = $2, "EvidenceRevision" = 1, "EvidencePlacementId" = $3, "EvidenceReference" = 'seed', "EvidenceRecordedAt" = $2, "FulfillmentStatus" = 4, "ProofEvidenceRevision" = 1, "ProofPlacementId" = $3, "ProofObservedAt" = $2, "ProofFailureCode" = 2 WHERE "Id" = $1""",
            ct,
            orderId,
            now,
            placementId);

    private static Task<int> RetryableFailureAsync(OrdersHarness harness, Guid orderId, DateTimeOffset now, string placementId, CancellationToken ct) =>
        Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            """UPDATE orders."Orders" SET "ApprovalStatus" = 2, "ApprovalActorId" = 'seed', "ApprovalReason" = 'seed', "ApprovalOccurredAt" = $2, "EvidenceRevision" = 1, "EvidencePlacementId" = $3, "EvidenceReference" = 'seed', "EvidenceRecordedAt" = $2, "FulfillmentStatus" = 2, "ProofEvidenceRevision" = 1, "ProofPlacementId" = $3, "ProofObservedAt" = $2, "ProofFailureCode" = 1 WHERE "Id" = $1""",
            ct,
            orderId,
            now,
            placementId);

    private static Task<int> SupersededFailureAsync(OrdersHarness harness, Guid orderId, DateTimeOffset now, string placementId, CancellationToken ct) =>
        Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            """UPDATE orders."Orders" SET "ApprovalStatus" = 2, "ApprovalActorId" = 'seed', "ApprovalReason" = 'seed', "ApprovalOccurredAt" = $2, "EvidenceRevision" = 2, "EvidencePlacementId" = $3, "EvidenceReference" = 'seed', "EvidenceRecordedAt" = $2, "FulfillmentStatus" = 4, "ProofEvidenceRevision" = 1, "ProofPlacementId" = $3, "ProofObservedAt" = $2, "ProofFailureCode" = 2 WHERE "Id" = $1""",
            ct,
            orderId,
            now,
            placementId);

    private static Task<int> ActiveOrderAsync(OrdersHarness harness, Guid orderId, DateTimeOffset now, MutableClock clock, string placementId, CancellationToken ct) =>
        Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            """UPDATE orders."Orders" SET "ApprovalStatus" = 2, "ApprovalActorId" = 'seed', "ApprovalReason" = 'seed', "ApprovalOccurredAt" = $2, "EvidenceRevision" = 1, "EvidencePlacementId" = $3, "EvidenceReference" = 'seed', "EvidenceRecordedAt" = $2, "FulfillmentStatus" = 3, "ProofEvidenceRevision" = 1, "ProofPlacementId" = $3, "ProofObservedAt" = $2, "DesiredRevision" = 1, "DesiredEnabled" = true, "DesiredNotAfter" = $4, "LicenseState" = 2, "LicenseExpiresAt" = $4, "AppliedDesiredRevision" = 1 WHERE "Id" = $1""",
            ct,
            orderId,
            now.AddMinutes(-5),
            placementId,
            clock.GetUtcNow().AddDays(1));

    private static Task<int> ExpiredProofAsync(OrdersHarness harness, Guid orderId, DateTimeOffset now, MutableClock clock, string placementId, CancellationToken ct) =>
        Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            """UPDATE orders."Orders" SET "ApprovalStatus" = 2, "ApprovalActorId" = 'seed', "ApprovalReason" = 'seed', "ApprovalOccurredAt" = $2, "EvidenceRevision" = 1, "EvidencePlacementId" = $3, "EvidenceReference" = 'seed', "EvidenceRecordedAt" = $2, "FulfillmentStatus" = 3, "ProofEvidenceRevision" = 1, "ProofPlacementId" = $3, "ProofObservedAt" = $4, "DesiredRevision" = 1, "DesiredEnabled" = true, "DesiredNotAfter" = $5, "LicenseState" = 2, "LicenseExpiresAt" = $5, "AppliedDesiredRevision" = 1 WHERE "Id" = $1""",
            ct,
            orderId,
            now.AddMinutes(-5),
            placementId,
            clock.GetUtcNow().AddMinutes(-16),
            clock.GetUtcNow().AddDays(1));

    private static Task<int> GrantPendingAsync(OrdersHarness harness, Guid orderId, DateTimeOffset now, MutableClock clock, string placementId, CancellationToken ct) =>
        Db.ExecuteAsync(
            harness.Postgres.Orders.ConnectionString,
            """UPDATE orders."Orders" SET "ApprovalStatus" = 2, "ApprovalActorId" = 'seed', "ApprovalReason" = 'seed', "ApprovalOccurredAt" = $2, "EvidenceRevision" = 1, "EvidencePlacementId" = $3, "EvidenceReference" = 'seed', "EvidenceRecordedAt" = $2, "FulfillmentStatus" = 3, "ProofEvidenceRevision" = 1, "ProofPlacementId" = $3, "ProofObservedAt" = $4, "DesiredRevision" = 1, "DesiredEnabled" = true, "DesiredNotAfter" = $5, "LicenseState" = 1, "LicenseExpiresAt" = $5, "AppliedDesiredRevision" = 1 WHERE "Id" = $1""",
            ct,
            orderId,
            now.AddMinutes(-5),
            placementId,
            clock.GetUtcNow().AddMinutes(-5),
            clock.GetUtcNow().AddDays(1));

    private sealed class ScriptedTenantDirectory : ITenantDirectory
    {
        private bool _inactive;
        private int _statusCode;

        public int CallCount { get; private set; }

        public void Refuse(HttpStatusCode status)
        {
            _inactive = false;
            _statusCode = (int)status;
        }

        public void MarkInactive() => _inactive = true;

        public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            _ = tenantId;
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return _inactive
                ? Task.FromResult(false)
                : throw new ApiException("fixture-directory-credential-refusal")
                {
                    ResponseStatusCode = _statusCode,
                };
        }
    }

    private sealed class DelayedTenantDirectory(TimeSpan firstDelay) : ITenantDirectory
    {
        private int _callCount;

        internal TaskCompletionSource SecondLookupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int CallCount => Volatile.Read(ref _callCount);

        internal CancellationToken FirstLookupToken { get; private set; }

        internal CancellationToken SecondLookupToken { get; private set; }

        public async Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            _ = tenantId;
            var call = Interlocked.Increment(ref _callCount);
            if (call == 1)
            {
                FirstLookupToken = cancellationToken;
                await Task.Delay(firstDelay, cancellationToken).ConfigureAwait(false);
                return true;
            }

            SecondLookupToken = cancellationToken;
            _ = SecondLookupEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    private sealed class MutableClock(DateTimeOffset value) : TimeProvider
    {
        private long _ticks = value.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        internal void Advance(TimeSpan delta)
        {
            var next = GetUtcNow().Add(delta);
            _ = Interlocked.Exchange(ref _ticks, next.UtcTicks);
        }
    }
}
#pragma warning restore MA0051, MA0136
