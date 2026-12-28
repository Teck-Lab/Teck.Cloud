#pragma warning disable CA2000
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Grpc.Core;
using Grpc.Net.Client;
using Npgsql;
using SharedKernel.Infrastructure.Auth;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Billing;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ApplyPaymentSnapshot.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using OrdersService = Teck.Cloud.Commerce.Orders.V2.Orders;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

namespace Orders.IntegrationTests;

/// <summary>Real HTTP/gRPC lifecycle operations shared by the commerce integration cases.</summary>
internal static class OrdersFlow
{
    internal const string WebhookPath = "/internal/billing/stripe/v1/webhook";

    internal static async Task<JsonObject> OfferAsync(CommerceHttp customer, HttpBearer token, string offerId, CancellationToken cancellationToken)
    {
        var response = await customer.GetAsync("/v1/commerce/catalog", token, cancellationToken).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK);
        return response.Json()["offers"]!.AsArray()
            .Select(offer => offer!.AsObject())
            .Single(offer => string.Equals((string?)offer["offerId"], offerId, StringComparison.Ordinal));
    }

    internal static async Task<JsonObject> CatalogAsync(CommerceHttp customer, HttpBearer token, CancellationToken cancellationToken)
    {
        var response = await customer.GetAsync("/v1/commerce/catalog", token, cancellationToken).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        return response.Json().AsObject();
    }

    internal static async Task<BasketState> PutBasketAsync(
        CommerceHttp customer,
        HttpBearer token,
        string offerId,
        IReadOnlyList<string> addOns,
        CancellationToken cancellationToken)
    {
        var current = await customer.GetAsync("/v1/commerce/basket", token, cancellationToken).ConfigureAwait(false);
        current.Status.ShouldBe(HttpStatusCode.OK);
        var expected = current.Json()["revision"]!.GetValue<uint>();
        var body = new JsonObject
        {
            ["selection"] = new JsonObject
            {
                ["offerId"] = offerId,
                ["addOnCodes"] = new JsonArray(addOns.Select(code => (JsonNode)JsonValue.Create(code)).ToArray()),
            },
            ["expectedRevision"] = expected,
        };
        var response = await customer.PutAsync("/v1/commerce/basket", token, body, cancellationToken).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK);
        var json = response.Json();
        json["revision"]!.GetValue<uint>().ShouldBe(expected + 1);
        return new BasketState(
            json["revision"]!.GetValue<uint>(),
            json["total"]?["amountMinor"]?.GetValue<long>() ?? 0,
            string.Equals((string?)json["selection"]?["offerId"], offerId, StringComparison.Ordinal));
    }

    internal static async Task<Checkout> CreatePayableOrderAsync(
        OrdersHarness stack,
        CommerceHttp customer,
        HttpBearer token,
        string offerId,
        IReadOnlyList<string> addOns,
        CancellationToken cancellationToken)
    {
        var basket = await PutBasketAsync(customer, token, offerId, addOns, cancellationToken).ConfigureAwait(false);
        basket.Selected.ShouldBeTrue();
        basket.TotalMinor.ShouldBeGreaterThan(0);
        var key = Guid.NewGuid().ToString("D");
        var body = new JsonObject { ["basketRevision"] = basket.Revision };
        JsonNode? response = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var created = await customer.PostAsync(
                "/v1/commerce/orders",
                token,
                body,
                cancellationToken,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = key }).ConfigureAwait(false);
            created.Status.ShouldBe(HttpStatusCode.Created, created.Body);
            response = created.Json();
            if (response["checkoutUrl"] is not null)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }

        _ = response.ShouldNotBeNull();
        var order = response["order"]!.AsObject();
        order["offerId"]!.GetValue<string>().ShouldBe(offerId);
        order["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        var orderId = Guid.Parse(order["orderId"]!.GetValue<string>());
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(TryProviderState(stack, orderId) is not null),
            TimeSpan.FromSeconds(30),
            "The real Stripe adapter did not bind a provider session.",
            cancellationToken).ConfigureAwait(false);
        var provider = stack.Stripe.State(orderId);
        provider.AmountMinor.ShouldBe(basket.TotalMinor);
        return new Checkout(
            orderId,
            Guid.Parse(order["subscriptionId"]!.GetValue<string>()),
            order,
            response["checkoutUrl"]?.GetValue<string>(),
            basket.TotalMinor,
            key,
            basket.Revision);
    }

    internal static async Task<JsonObject> AdminOrderAsync(CommerceHttp admin, HttpBearer staffToken, Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var response = await admin.GetAsync(AdminPath(tenantId, orderId), staffToken, cancellationToken).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        return response.Json().AsObject();
    }

    internal static async Task<JsonObject> CustomerOrderAsync(CommerceHttp customer, HttpBearer token, Guid orderId, CancellationToken cancellationToken)
    {
        var response = await customer.GetAsync("/v1/commerce/orders/" + orderId.ToString("D"), token, cancellationToken).ConfigureAwait(false);
        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        return response.Json().AsObject();
    }

    internal static Task<ApiResponse> AdminDecisionAsync(
        CommerceHttp admin,
        HttpBearer staffToken,
        Guid tenantId,
        Guid orderId,
        string decision,
        string reason,
        uint expectedRevision,
        CancellationToken cancellationToken) =>
        admin.PostAsync(
            AdminPath(tenantId, orderId) + "/decision",
            staffToken,
            new JsonObject
            {
                ["decision"] = decision,
                ["reason"] = reason,
                ["expectedRevision"] = expectedRevision,
            },
            cancellationToken);

    internal static Task<ApiResponse> AdminEvidenceAsync(
        CommerceHttp admin,
        HttpBearer staffToken,
        Guid tenantId,
        Guid orderId,
        Guid placementId,
        string evidenceReference,
        uint expectedRevision,
        CancellationToken cancellationToken) =>
        admin.PostAsync(
            AdminPath(tenantId, orderId) + "/placement-evidence",
            staffToken,
            new JsonObject
            {
                ["placementId"] = placementId.ToString("D"),
                ["evidenceReference"] = evidenceReference,
                ["expectedRevision"] = expectedRevision,
            },
            cancellationToken);

    internal static async Task WebhookAsync(OrdersHarness stack, string eventId, string type, Guid orderId, string objectType, CancellationToken cancellationToken)
    {
        var payload = stack.Stripe.WebhookPayload(eventId, type, orderId, objectType);
        var signature = stack.Stripe.SignatureHeader(payload, DateTimeOffset.UtcNow);
        using var webhook = new CommerceHttp(stack.OrdersHttpAddress);
        var response = await webhook.PostRawAsync(
            WebhookPath,
            payload,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Stripe-Signature"] = signature },
            cancellationToken).ConfigureAwait(false);
        response.Status.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.NoContent);
    }

    internal static Task WaitReceiptCompletedAsync(OrdersHarness stack, string eventId, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async token => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT \"Status\" FROM orders.\"ProviderEventReceipts\" WHERE \"AccountId\" = $1 AND \"EventId\" = $2",
                token,
                StripeProviderFixture.AccountId,
                eventId).ConfigureAwait(false) == 3,
            TimeSpan.FromSeconds(60),
            "The signed webhook receipt did not complete.",
            cancellationToken);

    internal static Task WaitPaymentAsync(OrdersHarness stack, Guid orderId, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async token => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                "SELECT \"PaymentStatus\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
                token,
                orderId).ConfigureAwait(false) == 2,
            TimeSpan.FromSeconds(90),
            "The authoritative paid period was not committed.",
            cancellationToken);

    internal static async Task<JsonObject> ApproveAsync(
        OrdersHarness stack,
        CommerceHttp admin,
        HttpBearer staffToken,
        Guid tenantId,
        Guid orderId,
        string reason,
        CancellationToken cancellationToken)
    {
        var order = await AdminOrderAsync(admin, staffToken, tenantId, orderId, cancellationToken).ConfigureAwait(false);
        var revision = order["revision"]!.GetValue<uint>();
        var decision = await AdminDecisionAsync(admin, staffToken, tenantId, orderId, "approve", reason, revision, cancellationToken).ConfigureAwait(false);
        decision.Status.ShouldBe(HttpStatusCode.OK, decision.Body);
        var approved = decision.Json().AsObject();
        approved["offerId"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        approved["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        approved["approval"]!["status"]!.GetValue<string>().ShouldBe("approved");
        approved["approval"]!["actorId"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        approved["approval"]!["reason"]!.GetValue<string>().ShouldBe(reason);
        _ = DateTimeOffset.Parse(approved["approval"]!["occurredAt"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        var audit = await Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"Reason\" FROM orders.\"OrderAudit\" WHERE \"OrderId\" = $1 AND \"Action\" = 1",
            cancellationToken,
            orderId).ConfigureAwait(false);
        audit.ShouldBe(reason);
        return approved;
    }

    internal static async Task<JsonObject> RecordEvidenceAsync(
        OrdersHarness stack,
        CommerceHttp admin,
        HttpBearer staffToken,
        Guid tenantId,
        Guid orderId,
        Guid subscriptionId,
        string tier,
        string evidenceReference,
        CancellationToken cancellationToken)
    {
        var placementId = string.Equals(tier, "dedicated", StringComparison.Ordinal)
            ? CommerceTestConfiguration.DedicatedPlacementId
            : CommerceTestConfiguration.SharedPlacementId;
        var binding = new PlacementBinding(tenantId, orderId, subscriptionId, placementId);
        var target = string.Equals(tier, "dedicated", StringComparison.Ordinal)
            ? stack.Postgres.DedicatedTarget
            : stack.Postgres.SharedTarget;
        await CommercePostgresFixture.BindPlacementAsync(target, binding, cancellationToken).ConfigureAwait(false);
        if (string.Equals(tier, "dedicated", StringComparison.Ordinal))
        {
            await stack.Postgres.WaitForStandbyBindingAsync(binding, cancellationToken).ConfigureAwait(false);
        }

        var order = await AdminOrderAsync(admin, staffToken, tenantId, orderId, cancellationToken).ConfigureAwait(false);
        var revision = order["revision"]!.GetValue<uint>();
        var evidence = await AdminEvidenceAsync(
            admin,
            staffToken,
            tenantId,
            orderId,
            placementId,
            evidenceReference,
            revision,
            cancellationToken).ConfigureAwait(false);
        evidence.Status.ShouldBe(HttpStatusCode.OK, evidence.Body);
        var recorded = evidence.Json().AsObject();
        recorded["offerId"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        recorded["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        return recorded;
    }

    internal static async Task<JsonObject> WaitActiveAsync(
        OrdersHarness stack,
        CommerceHttp customer,
        CommerceHttp admin,
        HttpBearer customerToken,
        HttpBearer staffToken,
        Guid tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        JsonObject? active = null;
        await BoundedWait.UntilAsync(
            async token =>
            {
                var response = await customer.GetAsync("/v1/commerce/orders/" + orderId.ToString("D"), customerToken, token).ConfigureAwait(false);
                if (response.Status != HttpStatusCode.OK)
                {
                    return false;
                }

                var order = response.Json().AsObject();
                if (!string.Equals((string?)order["status"], "active", StringComparison.Ordinal) || order["license"] is null)
                {
                    return false;
                }

                active = order;
                return true;
            },
            TimeSpan.FromMinutes(3),
            "The order never became active through the real outbox, broker and inbox path.",
            cancellationToken).ConfigureAwait(false);
        _ = active.ShouldNotBeNull();
        var adminOrder = await AdminOrderAsync(admin, staffToken, tenantId, orderId, cancellationToken).ConfigureAwait(false);
        string.Equals((string?)adminOrder["status"], "active", StringComparison.Ordinal).ShouldBeTrue();
        string.Equals((string?)adminOrder["fulfillment"]!["status"], "ready", StringComparison.Ordinal).ShouldBeTrue();
        (adminOrder["license"] is null).ShouldBeTrue();
        var desired = await DesiredRevisionAsync(stack, orderId, cancellationToken).ConfigureAwait(false);
        desired.ShouldBeGreaterThan(0u);
        var applied = await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"AppliedDesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId).ConfigureAwait(false);
        applied.ShouldBe(desired);
        return active;
    }

    internal static async Task<uint> DesiredRevisionAsync(OrdersHarness stack, Guid orderId, CancellationToken cancellationToken)
    {
        var value = await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            "SELECT \"DesiredRevision\" FROM orders.\"Orders\" WHERE \"Id\" = $1",
            cancellationToken,
            orderId).ConfigureAwait(false);
        return checked((uint)value);
    }

    internal static Task<string> WorkloadTokenAsync(CommerceKeycloakFixture keycloak, CancellationToken cancellationToken) =>
        ClientCredentialsTokenAsync(
            keycloak,
            keycloak.OrdersWorkloadClientId,
            keycloak.OrdersWorkloadClientSecret,
            CommerceAuth.LicensingGrpcAudience,
            cancellationToken);

    internal static async Task<string> ClientCredentialsTokenAsync(
        CommerceKeycloakFixture keycloak,
        string clientId,
        string clientSecret,
        string audience,
        CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        var client = new OAuthTokenClient(http, new OAuthClientOptions
        {
            TokenEndpoint = keycloak.TokenEndpoint,
            ClientId = clientId,
            ClientSecret = clientSecret,
            Transport = IdentityTransport.IsolatedDevelopment,
        });
        var token = await client.ClientCredentialsAsync(audience, cancellationToken).ConfigureAwait(false);
        return token.AccessToken;
    }

    internal static async Task<string> CustomerOrdersTokenAsync(
        CommerceKeycloakFixture keycloak,
        string customerToken,
        string organizationAlias,
        CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        var client = new OAuthTokenClient(http, new OAuthClientOptions
        {
            TokenEndpoint = keycloak.TokenEndpoint,
            ClientId = keycloak.CustomerEdgeClientId,
            ClientSecret = keycloak.CustomerEdgeClientSecret,
            Transport = IdentityTransport.IsolatedDevelopment,
        });
        var token = await client.ExchangeForOrganizationAsync(CommerceAuth.OrdersHttpAudience, customerToken, organizationAlias, cancellationToken).ConfigureAwait(false);
        return token.AccessToken;
    }

    internal static async Task<string> AdminOrdersTokenAsync(
        CommerceKeycloakFixture keycloak,
        string staffToken,
        CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        var client = new OAuthTokenClient(http, new OAuthClientOptions
        {
            TokenEndpoint = keycloak.TokenEndpoint,
            ClientId = keycloak.AdminEdgeClientId,
            ClientSecret = keycloak.AdminEdgeClientSecret,
            Transport = IdentityTransport.IsolatedDevelopment,
        });
        var token = await client.ExchangeAsync(CommerceAuth.OrdersHttpAudience, staffToken, cancellationToken).ConfigureAwait(false);
        return token.AccessToken;
    }

    internal static GrpcChannel OrdersChannel(OrdersHarness stack) => GrpcChannel.ForAddress(
        stack.OrdersAddress,
        new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true },
        });

    internal static Activity? StartTrace(string? traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return null;
        }

        var activity = new Activity("commerce.private-rpc");
        _ = activity.SetParentId(ActivityTraceId.CreateFromString(traceId), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        _ = activity.Start();
        return activity;
    }

    internal static Metadata BindingHeaders(
        string? token,
        Guid tenantId,
        Guid? orderId,
        Guid? subscriptionId,
        uint? desiredRevision)
    {
        var metadata = new Metadata
        {
            { CommerceAuth.TenantBindingMetadataKey, tenantId.ToString("D") },
        };
        if (!string.IsNullOrWhiteSpace(token))
        {
            metadata.Add("authorization", "Bearer " + token);
        }

        if (orderId is { } order)
        {
            metadata.Add(CommerceAuth.OrderBindingMetadataKey, order.ToString("D"));
        }

        if (subscriptionId is { } subscription)
        {
            metadata.Add(CommerceAuth.SubscriptionBindingMetadataKey, subscription.ToString("D"));
        }

        if (desiredRevision is { } revision)
        {
            metadata.Add(CommerceAuth.DesiredRevisionBindingMetadataKey, revision.ToString(CultureInfo.InvariantCulture));
        }

        return metadata;
    }

    internal static async Task<bool> CheckEntitlementAsync(
        OrdersHarness stack,
        string? token,
        Guid tenantId,
        Guid orderId,
        Guid subscriptionId,
        uint desiredRevision,
        CancellationToken cancellationToken,
        string? traceId = null)
    {
        using var activity = StartTrace(traceId);
        using var channel = OrdersChannel(stack);
        var client = new OrdersService.OrdersClient(channel);
        var response = await client.CheckCurrentEntitlementAsync(
            new OrdersV2.CheckCurrentEntitlementRequest
            {
                TenantId = tenantId.ToString("D"),
                OrderId = orderId.ToString("D"),
                SubscriptionId = subscriptionId.ToString("D"),
                DesiredRevision = desiredRevision,
            },
            BindingHeaders(token, tenantId, orderId, subscriptionId, desiredRevision),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return response.Eligible;
    }

    internal static string AdminPath(Guid tenantId, Guid orderId) =>
        "/v1/admin/commerce/tenants/" + tenantId.ToString("D") + "/orders/" + orderId.ToString("D");

    internal static async Task<Checkout> ActivateAsync(
        OrdersHarness stack,
        CommerceHttp customer,
        CommerceHttp admin,
        CustomerAccount account,
        HttpBearer customerToken,
        HttpBearer staffToken,
        string tier,
        IReadOnlyList<string> addOns,
        CancellationToken cancellationToken)
    {
        var offerId = string.Equals(tier, "dedicated", StringComparison.Ordinal)
            ? CommerceTestConfiguration.DedicatedOfferId
            : CommerceTestConfiguration.SharedOfferId;
        var checkout = await CreatePayableOrderAsync(stack, customer, customerToken, offerId, addOns, cancellationToken).ConfigureAwait(false);
        stack.Stripe.MarkPaid(checkout.OrderId, stack.Stripe.Now.AddMonths(1));
        var paidEvent = "evt_active_" + checkout.OrderId.ToString("N");
        await WebhookAsync(stack, paidEvent, "checkout.session.completed", checkout.OrderId, "checkout.session", cancellationToken).ConfigureAwait(false);
        await WaitReceiptCompletedAsync(stack, paidEvent, cancellationToken).ConfigureAwait(false);
        await WaitPaymentAsync(stack, checkout.OrderId, cancellationToken).ConfigureAwait(false);
        _ = await ApproveAsync(stack, admin, staffToken, account.TenantId, checkout.OrderId, "fixture-active-approval", cancellationToken).ConfigureAwait(false);
        _ = await RecordEvidenceAsync(
            stack,
            admin,
            staffToken,
            account.TenantId,
            checkout.OrderId,
            checkout.SubscriptionId,
            tier,
            "fixture-active-evidence-" + checkout.OrderId.ToString("N"),
            cancellationToken).ConfigureAwait(false);
        _ = await OrdersLicenseDelivery.ActivateAsync(stack, checkout, account.TenantId, 0, cancellationToken).ConfigureAwait(false);
        _ = await WaitActiveAsync(
            stack,
            customer,
            admin,
            customerToken,
            staffToken,
            account.TenantId,
            checkout.OrderId,
            cancellationToken).ConfigureAwait(false);
        return checkout;
    }

    internal static Task RestartOrdersWithProviderWorkAsync(
        OrdersHarness stack,
        int leaseSeconds,
        int ambiguityHours,
        CancellationToken cancellationToken) =>
        stack.Orders.RestartAsync(
            [
                .. stack.Arguments(),
                "--CommerceOrders:ProviderWork:LeaseSeconds=" + leaseSeconds.ToString(CultureInfo.InvariantCulture),
                "--CommerceOrders:ProviderWork:AmbiguityHours=" + ambiguityHours.ToString(CultureInfo.InvariantCulture),
            ],
            cancellationToken);

    internal static async Task RestartOrdersWithStandardWorkAsync(OrdersHarness stack)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await stack.Orders.RestartAsync(stack.Arguments(), cleanup.Token).ConfigureAwait(false);
    }

    internal static async Task MigrateAndStartOrdersAsync(OrdersHarness stack, CancellationToken cancellationToken)
    {
        const string history = """SELECT string_agg("MigrationId" || ':' || xmin::text, ',' ORDER BY "MigrationId") FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261127000000_InitialOrders'""";
        var connection = stack.Postgres.Orders.ConnectionString;
        var initialMigration = await Db.TextAsync(connection, history, cancellationToken).ConfigureAwait(false);
        initialMigration.ShouldNotBeNullOrEmpty();
        await stack.MigrateOrdersAsync(cancellationToken).ConfigureAwait(false);
        (await Db.TextAsync(connection, history, cancellationToken).ConfigureAwait(false)).ShouldBe(initialMigration);
        await stack.StartOrdersAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static JsonObject BasketWrite(uint revision, string offerId) => new()
    {
        ["expectedRevision"] = revision,
        ["selection"] = new JsonObject { ["offerId"] = offerId, ["addOnCodes"] = new JsonArray() },
    };

    internal static async Task<ApiResponse[]> RaceBasketWritesAsync(
        string connectionString,
        bool inserting,
        Func<string, Task<ApiResponse>> write,
        CancellationToken cancellationToken)
    {
        var locker = new NpgsqlConnection(connectionString);
        await using var lockerLifetime = locker.ConfigureAwait(false);
        await locker.OpenAsync(cancellationToken).ConfigureAwait(false);
        var transaction = await locker.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionLifetime = transaction.ConfigureAwait(false);

        // SHARE allows the initial reads, but stalls both writes after the revision check.
        var command = new NpgsqlCommand("LOCK TABLE orders.\"Baskets\" IN SHARE MODE", locker, transaction);
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var shared = write(CommerceTestConfiguration.SharedOfferId);
        var dedicated = write(CommerceTestConfiguration.DedicatedOfferId);
        var responses = Task.WhenAll(shared, dedicated);
        var operation = inserting ? "INSERT" : "UPDATE";
        try
        {
            await BoundedWait.UntilAsync(
                async probe =>
                {
                    shared.IsCompleted.ShouldBeFalse("The shared writer must still be waiting for persistence.");
                    dedicated.IsCompleted.ShouldBeFalse("The dedicated writer must still be waiting for persistence.");
                    return await CountBlockedBasketWritesAsync(connectionString, locker.ProcessID, inserting, probe).ConfigureAwait(false) == 2;
                },
                TimeSpan.FromSeconds(7),
                $"Expected two basket {operation} attempts blocked by the test transaction.",
                cancellationToken).ConfigureAwait(false);
            shared.IsCompleted.ShouldBeFalse();
            dedicated.IsCompleted.ShouldBeFalse();
            Console.WriteLine($"basket conflict: {operation} blocked writers=2");
        }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await transaction.RollbackAsync(cleanup.Token).ConfigureAwait(false);
            }
            finally
            {
                // Always drain the requests; preserve the observation error if the probe failed.
                await ((Task)responses).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        return await responses.ConfigureAwait(false);
    }

    internal static JsonNode AssertBasketWinner(ApiResponse[] results, uint revision)
    {
        var winnerIndex = results[0].Status == HttpStatusCode.OK ? 0 : 1;
        var winner = results[winnerIndex];
        winner.Status.ShouldBe(HttpStatusCode.OK, winner.Body);
        AssertMutationProblem(results[1 - winnerIndex], HttpStatusCode.Conflict, "stale_revision");
        var body = winner.Json();
        var expectedOffer = winnerIndex == 0 ? CommerceTestConfiguration.SharedOfferId : CommerceTestConfiguration.DedicatedOfferId;
        body["selection"]!["offerId"]!.GetValue<string>().ShouldBe(expectedOffer);
        body["selection"]!["addOnCodes"]!.AsArray().ShouldBeEmpty();
        body["revision"]!.GetValue<uint>().ShouldBe(revision);
        return body;
    }

    internal static async Task<Guid> AssertCommittedBasketAsync(
        string connectionString,
        CustomerAccount account,
        JsonNode winner,
        CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await using var connectionLifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = new NpgsqlCommand(
            "SELECT \"Id\", \"OfferId\", \"AddOnCodesCsv\", \"TotalAmountMinor\", \"TotalCurrency\", \"Revision\", \"IsDeleted\" " +
            "FROM orders.\"Baskets\" WHERE \"TenantId\" = $1 AND \"SubjectId\" = $2",
            connection);
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(account.TenantId.ToString("D"));
        _ = command.Parameters.AddWithValue(account.SubjectId);
        var row = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var rowLifetime = row.ConfigureAwait(false);
        (await row.ReadAsync(cancellationToken).ConfigureAwait(false)).ShouldBeTrue("The winning basket must be committed.");
        var id = row.GetGuid(0);
        row.GetString(1).ShouldBe(winner["selection"]!["offerId"]!.GetValue<string>());
        row.GetString(2).ShouldBeEmpty();
        row.GetInt64(3).ShouldBe(winner["total"]!["amountMinor"]!.GetValue<long>());
        row.GetString(4).ShouldBe(winner["total"]!["currency"]!.GetValue<string>());
        row.GetInt64(5).ShouldBe(winner["revision"]!.GetValue<long>());
        row.GetBoolean(6).ShouldBeFalse();
        (await row.ReadAsync(cancellationToken).ConfigureAwait(false)).ShouldBeFalse("Only one basket row may exist for the subject.");
        return id;
    }

    internal static void AssertMutationProblem(ApiResponse response, HttpStatusCode status, string code)
    {
        response.Status.ShouldBe(status, response.Body);
        response.Json()["code"]!.GetValue<string>().ShouldBe(code);
    }

    internal static BillingOrder ToBillingOrder(OrderWorkFact facts) => new(
        Guid.Parse(facts.TenantId),
        facts.OrderId,
        facts.SubscriptionId,
        facts.OfferId,
        facts.Tier == (int)Tier.Dedicated ? "dedicated" : "shared",
        PriceSnapshot.Decode(facts.VerifiedPriceSnapshot),
        facts.SessionId,
        facts.ProviderSubscriptionId,
        facts.CheckoutRequestedAt,
        facts.ProviderInvoiceId,
        facts.PaidThrough)
    {
        CheckoutRecovery = facts.CheckoutRecoveryWindowStart is { } windowStart &&
                           facts.CheckoutRecoveryWindowEnd is { } windowEnd
            ? new CheckoutRecoveryState(
                windowStart,
                windowEnd,
                facts.CheckoutRecoveryCursor,
                facts.CheckoutRecoverySessionId,
                facts.CheckoutRecoverySubscriptionId)
            : null,
        AttemptedAt = facts.CheckoutRecoveryWindowStart is { } start
            ? start.Add(Order.CheckoutAttemptLookback)
            : facts.LastCheckoutAttemptAt,
    };

    internal static Task AwaitNoPendingVerificationAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1""",
                probe,
                orderId).ConfigureAwait(false) == 0,
            TimeSpan.FromSeconds(30),
            "The paid order still had an in-flight verification job.",
            cancellationToken);

    internal static async Task<Guid> EnsurePendingVerificationJobAsync(
        OrdersHarness stack,
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var existing = await Db.TextAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "Id"::text FROM orders."ReconciliationJobs" WHERE "TenantId" = $1 AND "OrderId" = $2 AND "Kind" = 2 AND "Status" = 1 AND "IsDeleted" = FALSE ORDER BY "DueAt" LIMIT 1""",
            cancellationToken,
            tenantId,
            orderId).ConfigureAwait(false);
        if (existing is not null)
        {
            _ = await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """WITH parked AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now() + interval '1 hour', "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "Id" = $1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM parked""",
                cancellationToken,
                Guid.Parse(existing)).ConfigureAwait(false);
            return Guid.Parse(existing);
        }

        var jobId = Guid.NewGuid();
        var sql = string.Join(
            '\n',
            "WITH inserted AS (",
            "    INSERT INTO orders.\"ReconciliationJobs\"",
            "        (\"Id\", \"CreatedAt\", \"UpdatedOn\", \"IsDeleted\", \"TenantId\", \"OrderId\", \"Kind\", \"Status\", \"DueAt\", \"Attempts\")",
            "    VALUES ($1, now(), now(), FALSE, $2, $3, 2, 1, now() + interval '1 hour', 0)",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM inserted");
        (await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, sql, cancellationToken, jobId, tenantId, orderId).ConfigureAwait(false)).ShouldBe(1);
        return jobId;
    }

    internal static async Task<Guid> InsertReceivedReceiptAsync(
        OrdersHarness stack,
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var receiptId = Guid.NewGuid();
        var sql = string.Join(
            '\n',
            "WITH inserted AS (",
            "    INSERT INTO orders.\"ProviderEventReceipts\"",
            "        (\"Id\", \"CreatedAt\", \"UpdatedOn\", \"IsDeleted\", \"AccountId\", \"EventId\", \"EventType\", \"PayloadHash\", \"ReceivedAt\", \"Status\", \"Attempts\", \"OrderId\", \"TenantId\")",
            "    VALUES ($1, now(), now(), FALSE, $2, $3, 'checkout.session.completed', 'stale-observation', now(), 1, 0, $4, $5)",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM inserted");
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            sql,
            cancellationToken,
            receiptId,
            StripeProviderFixture.AccountId,
            "evt_stale_" + receiptId.ToString("N"),
            orderId,
            tenantId).ConfigureAwait(false)).ShouldBe(1);
        return receiptId;
    }

    internal static Task AwaitStoredCheckoutExpiryAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutUrl" IS NOT NULL AND "CheckoutExpiresAt" IS NOT NULL""",
                probe,
                orderId).ConfigureAwait(false) == 1,
            TimeSpan.FromSeconds(30),
            "The binding did not persist the provider session expiry.",
            cancellationToken);

    internal static async Task AssertNewerObservationWinsAsync(
        OrdersHarness stack,
        NpgsqlDataSource dataSource,
        string tenantId,
        Guid orderId,
        Guid jobId,
        string sessionId,
        string subscriptionId,
        DateTimeOffset newerAt,
        CancellationToken cancellationToken)
    {
        var newerToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, jobId, newerToken, cancellationToken).ConfigureAwait(false)).ShouldBe(1);
        var newer = new BillingReconciliation(
            BillingEvidenceStatus.Paid,
            BillingProviderMode.Test,
            StripeProviderFixture.AccountId,
            sessionId,
            subscriptionId,
            InvoiceId: null,
            ChargeId: null,
            PaymentIntentId: null,
            PaidPeriodStart: null,
            PaidPeriodEnd: newerAt.AddMonths(2),
            AmountPaidMinor: null,
            Currency: null,
            VerifiedAtUtc: newerAt,
            FailureCode: null);
        var applied = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new ApplyPaymentSnapshotCommand(tenantId, orderId, jobId, newerToken, newer) { RetrySeconds = 300 },
            cancellationToken).ConfigureAwait(false);
        applied.IsError.ShouldBeFalse();
        applied.Value.ShouldBeTrue();
        var committed = await PaymentFenceSnapshotAsync(dataSource, orderId, cancellationToken).ConfigureAwait(false);

        var olderToken = Guid.NewGuid();
        (await ForgeJobLeaseAsync(stack, jobId, olderToken, cancellationToken).ConfigureAwait(false)).ShouldBe(1);
        var older = newer with
        {
            PaidPeriodEnd = newerAt.AddMonths(1),
            VerifiedAtUtc = newerAt.AddSeconds(-1),
        };
        var replayed = await ProviderReconciliationLeaseTestHelpers.InvokeOrdersAsync(
            stack,
            tenantId,
            new ApplyPaymentSnapshotCommand(tenantId, orderId, jobId, olderToken, older) { RetrySeconds = 300 },
            cancellationToken).ConfigureAwait(false);
        replayed.IsError.ShouldBeFalse();
        replayed.Value.ShouldBeTrue();
        (await PaymentFenceSnapshotAsync(dataSource, orderId, cancellationToken).ConfigureAwait(false)).ShouldBe(committed);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT "Status" FROM orders."ReconciliationJobs" WHERE "Id" = $1""",
            cancellationToken,
            jobId).ConfigureAwait(false)).ShouldBe((long)ReconciliationStatus.Pending);
    }

    internal static Task WaitForBlockedOrdersUpdateAsync(OrdersHarness stack, CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state = 'active' AND wait_event_type = 'Lock' AND query LIKE '%UPDATE orders."Orders"%'""",
                probe).ConfigureAwait(false) >= 1,
            TimeSpan.FromSeconds(15),
            "The stale undispatched cleanup never attempted its fenced order update.",
            cancellationToken);

    internal static async Task ResetToInnerWindowCreateAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        // Inside the durable retention window, with no binding, lease or
        // recovery evidence, the next claim must take the real create path.
        _ = await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            string.Join(
                '\n',
                "WITH reset AS (",
                "    UPDATE orders.\"Orders\"",
                "    SET \"CheckoutProviderSessionId\" = NULL,",
                "        \"CheckoutUrl\" = NULL,",
                "        \"CheckoutExpiresAt\" = NULL,",
                "        \"CheckoutSessionBoundAt\" = NULL,",
                "        \"CheckoutLeaseToken\" = NULL,",
                "        \"CheckoutLeaseUntil\" = NULL,",
                "        \"CheckoutCreateForbiddenAt\" = NULL,",
                "        \"CheckoutLookupOnlyAt\" = NULL,",
                "        \"CheckoutCreateAttempts\" = 1,",
                "        \"CheckoutRecoveryWindowStart\" = NULL,",
                "        \"CheckoutRecoveryWindowEnd\" = NULL,",
                "        \"CheckoutRecoveryCursor\" = NULL,",
                "        \"CheckoutRecoverySessionId\" = NULL,",
                "        \"CheckoutRecoverySubscriptionId\" = NULL,",
                "        \"CheckoutLastErrorCategory\" = NULL,",
                "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
                "        \"LastCheckoutAttemptAt\" = now() - interval '1 minute',",
                "        \"CheckoutCreateDeadline\" = now() + interval '23 hours'",
                "    WHERE \"Id\" = $1",
                "    RETURNING 1",
                ")",
                "SELECT count(*) FROM reset"),
            cancellationToken,
            orderId).ConfigureAwait(false);
    }

    internal static Task WaitForInitialVerificationToResettleAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1 AND "DueAt" <= now() + interval '1 minute'""",
                probe,
                orderId).ConfigureAwait(false) == 0,
            TimeSpan.FromSeconds(30),
            "The initial payment verification job did not settle before the pause was armed.",
            cancellationToken);

    internal static async Task<string> AwaitBoundProviderSessionAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            _ => Task.FromResult(stack.Stripe.CreateCount(orderId) == 1),
            TimeSpan.FromSeconds(30),
            "The provider checkout was not created.",
            cancellationToken).ConfigureAwait(false);
        await BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                connectionString,
                """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NOT NULL""",
                probe,
                orderId).ConfigureAwait(false) == 1,
            TimeSpan.FromSeconds(30),
            "The binding did not persist the provider session.",
            cancellationToken).ConfigureAwait(false);
        var boundSession = await Db.TextAsync(
            connectionString,
            """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            orderId).ConfigureAwait(false);
        boundSession.ShouldBe(stack.Stripe.State(orderId).SessionId);
        return boundSession!;
    }

    internal static async Task ExpireCheckoutAndRequeueCreateAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken,
        (DateTimeOffset Start, DateTimeOffset End)? recoveryWindow = null)
    {
        // A supplied window sets both the durable first-attempt anchor and the
        // provider scan range, isolating the scenario from unrelated sessions.
        var windowColumns = recoveryWindow is null
            ? "        \"CheckoutRecoveryWindowStart\" = NULL,\n        \"CheckoutRecoveryWindowEnd\" = NULL,"
            : "        \"CheckoutRecoveryWindowStart\" = $2,\n        \"CheckoutRecoveryWindowEnd\" = $3,";

        var expireSql = string.Join(
            '\n',
            "WITH expired AS (",
            "    UPDATE orders.\"Orders\"",
            "    SET \"CheckoutProviderSessionId\" = NULL,",
            "        \"CheckoutUrl\" = NULL,",
            "        \"CheckoutExpiresAt\" = NULL,",
            "        \"CheckoutSessionBoundAt\" = NULL,",
            "        \"CheckoutLeaseToken\" = NULL,",
            "        \"CheckoutLeaseUntil\" = NULL,",
            windowColumns,
            "        \"CheckoutRecoveryCursor\" = NULL,",
            "        \"CheckoutRecoverySessionId\" = NULL,",
            "        \"CheckoutRecoverySubscriptionId\" = NULL,",
            "        \"CheckoutRequestedAt\" = now() - interval '25 hours',",
            "        \"LastCheckoutAttemptAt\" = now() - interval '25 hours'",
            "    WHERE \"Id\" = $1",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM expired");
        _ = recoveryWindow is { } window
            ? await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, expireSql, cancellationToken, orderId, window.Start, window.End).ConfigureAwait(false)
            : await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, expireSql, cancellationToken, orderId).ConfigureAwait(false);

        _ = await RequeueCheckoutJobAsync(stack, orderId, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task ExpireCheckoutAndRequeueCreateInsideWindowAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        // The durable first-attempt anchor stays one hour old, so the create
        // window is still open; only provider evidence may forbid the replay.
        var expireSql = string.Join(
            '\n',
            "WITH expired AS (",
            "    UPDATE orders.\"Orders\"",
            "    SET \"CheckoutProviderSessionId\" = NULL,",
            "        \"CheckoutUrl\" = NULL,",
            "        \"CheckoutExpiresAt\" = NULL,",
            "        \"CheckoutSessionBoundAt\" = NULL,",
            "        \"CheckoutLeaseToken\" = NULL,",
            "        \"CheckoutLeaseUntil\" = NULL,",
            "        \"CheckoutRecoveryWindowStart\" = NULL,",
            "        \"CheckoutRecoveryWindowEnd\" = NULL,",
            "        \"CheckoutRecoveryCursor\" = NULL,",
            "        \"CheckoutRecoverySessionId\" = NULL,",
            "        \"CheckoutRecoverySubscriptionId\" = NULL,",
            "        \"CheckoutRequestedAt\" = now() - interval '2 hours',",
            "        \"LastCheckoutAttemptAt\" = now() - interval '1 hour'",
            "    WHERE \"Id\" = $1",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM expired");
        _ = await Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, expireSql, cancellationToken, orderId).ConfigureAwait(false);

        _ = await RequeueCheckoutJobAsync(stack, orderId, cancellationToken).ConfigureAwait(false);
    }

    internal static Task WaitForCheckoutJobAsync(
        OrdersHarness stack,
        Guid orderId,
        int expectedStatus,
        string expectedCategory,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe => await Db.ScalarAsync(
                stack.Postgres.Orders.ConnectionString,
                """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = $2 AND "LastErrorCategory" = $3""",
                probe,
                orderId,
                (long)expectedStatus,
                expectedCategory).ConfigureAwait(false) == 1,
            TimeSpan.FromSeconds(90),
            string.Create(
                CultureInfo.InvariantCulture,
                $"The checkout job did not record {expectedStatus}/{expectedCategory}."),
            cancellationToken);

    internal static async Task<string> WaitForRecoveryCursorAsync(
        OrdersHarness stack,
        Guid orderId,
        string prefix,
        string because,
        CancellationToken cancellationToken)
    {
        string? cursor = null;
        await BoundedWait.UntilAsync(
            async probe =>
            {
                cursor = await Db.TextAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """SELECT "CheckoutRecoveryCursor" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    orderId).ConfigureAwait(false);
                return cursor?.StartsWith(prefix, StringComparison.Ordinal) == true;
            },
            TimeSpan.FromSeconds(180),
            because,
            cancellationToken).ConfigureAwait(false);
        return cursor!;
    }

    internal static Task<long> NudgeCheckoutJobAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """WITH due AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "Status" = 1 RETURNING 1) SELECT count(*) FROM due""",
            cancellationToken,
            orderId);

    internal static Task<long> RequeueCheckoutJobAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """WITH requeued AS (UPDATE orders."ReconciliationJobs" SET "Status" = 1, "DueAt" = now(), "LeaseToken" = NULL, "LeaseUntil" = NULL, "CompletedAt" = NULL WHERE "OrderId" = $1 AND "Kind" = 1 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM requeued""",
            cancellationToken,
            orderId);

    internal static async Task AssertCheckoutUnboundWithoutSecondCreateAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var connectionString = stack.Postgres.Orders.ConnectionString;
        (await Db.ScalarAsync(
            connectionString,
            """SELECT count(*) FROM orders."Orders" WHERE "Id" = $1 AND "CheckoutProviderSessionId" IS NULL""",
            cancellationToken,
            orderId).ConfigureAwait(false)).ShouldBe(1);
        stack.Stripe.CreateCount(orderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(orderId).ShouldBe(1);
    }

    internal static async Task AssertCheckoutBoundAsync(
        OrdersHarness stack,
        Guid orderId,
        string expectedSessionId,
        CancellationToken cancellationToken)
    {
        var connectionString = stack.Postgres.Orders.ConnectionString;
        await BoundedWait.UntilAsync(
            async probe => string.Equals(
                await Db.TextAsync(
                    connectionString,
                    """SELECT "CheckoutProviderSessionId" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    orderId).ConfigureAwait(false),
                expectedSessionId,
                StringComparison.Ordinal),
            TimeSpan.FromSeconds(90),
            "The intent did not adopt the verified provider session.",
            cancellationToken).ConfigureAwait(false);
        stack.Stripe.CreateCount(orderId).ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(orderId).ShouldBe(1);
    }

    internal static async Task AssertRecoveredCheckoutCompletesOnceAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);
        stack.Stripe.SessionCreateAttemptCount(orderId).ShouldBe(1);
        (await Db.ScalarAsync(
            stack.Postgres.Orders.ConnectionString,
            """SELECT count(*) FROM orders."ReconciliationJobs" WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1""",
            cancellationToken,
            orderId).ConfigureAwait(false)).ShouldBe(1);

        stack.Stripe.MarkPaid(orderId, DateTimeOffset.UtcNow.AddMonths(1));
        await WaitPaidAfterVerificationNudgeAsync(stack, orderId, cancellationToken).ConfigureAwait(false);
        stack.Stripe.State(orderId).CreateCount.ShouldBe(1);
    }

    internal static Task<long> ForgeJobLeaseAsync(
        OrdersHarness stack,
        Guid jobId,
        Guid token,
        CancellationToken cancellationToken)
    {
        var sql = string.Join(
            '\n',
            "WITH leased AS (",
            "    UPDATE orders.\"ReconciliationJobs\"",
            "    SET \"LeaseToken\" = $2, \"LeaseUntil\" = now() + interval '5 minutes'",
            "    WHERE \"Id\" = $1 AND \"Status\" = 1 AND \"IsDeleted\" = FALSE",
            "    RETURNING 1",
            ")",
            "SELECT count(*) FROM leased");
        return Db.ScalarAsync(stack.Postgres.Orders.ConnectionString, sql, cancellationToken, jobId, token);
    }

    internal static Task WaitPaidAfterVerificationNudgeAsync(
        OrdersHarness stack,
        Guid orderId,
        CancellationToken cancellationToken) =>
        BoundedWait.UntilAsync(
            async probe =>
            {
                _ = await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """WITH nudged AS (UPDATE orders."ReconciliationJobs" SET "DueAt" = now() WHERE "OrderId" = $1 AND "Kind" = 2 AND "Status" = 1 AND "IsDeleted" = FALSE RETURNING 1) SELECT count(*) FROM nudged""",
                    probe,
                    orderId).ConfigureAwait(false);
                return await Db.ScalarAsync(
                    stack.Postgres.Orders.ConnectionString,
                    """SELECT "PaymentStatus" FROM orders."Orders" WHERE "Id" = $1""",
                    probe,
                    orderId).ConfigureAwait(false) == 2;
            },
            TimeSpan.FromSeconds(90),
            "The durable payment verification did not commit the paid period without a webhook.",
            cancellationToken);

    private static Task<long> CountBlockedBasketWritesAsync(string connectionString, int lockerPid, bool inserting, CancellationToken cancellationToken)
    {
        const string query = "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND state = 'active' " +
            "AND wait_event_type = 'Lock' AND $1 = ANY(pg_blocking_pids(pid)) AND ltrim(query) LIKE $2";
        return Db.ScalarAsync(
            connectionString,
            query,
            cancellationToken,
            lockerPid,
            inserting ? "INSERT INTO orders.\"Baskets\" %" : "UPDATE orders.\"Baskets\" %");
    }

    private static Task<string?> PaymentFenceSnapshotAsync(
        NpgsqlDataSource dataSource,
        Guid orderId,
        CancellationToken cancellationToken) =>
        ProviderReconciliationLeaseTestHelpers.SnapshotAsync(
            dataSource,
            """SELECT jsonb_build_array("PaymentStatus", "Revision", "DesiredRevision", "PaidThrough", "PaymentVerifiedAt", "PaymentObservedAt", "CheckoutProviderSessionId", "ProviderSubscriptionId", "ProviderMode")::text FROM orders."Orders" WHERE "Id" = $1""",
            cancellationToken,
            orderId);

#pragma warning disable SA1202 // Test helper stays beside the provider reconciliation helpers it supports.
    internal static ProviderState? TryProviderState(OrdersHarness stack, Guid orderId)
    {
        try
        {
            return stack.Stripe.State(orderId);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }
#pragma warning restore SA1202
}
