using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Grpc.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.V2;
using Xunit;

#pragma warning disable CA1707 // The service suffix identifies the extraction witness.
#pragma warning disable SA1117 // Keep each scripted reply adjacent to its scenario assertions.

namespace Orders.IntegrationTests;

/// <summary>Exercises the real resolver and scoped PostgreSQL reread through every Orders customer HTTP surface.</summary>
/// <param name="fixture">The seeded active Orders checkout and real host.</param>
public sealed class OrdersProjectionTests(OrdersProjectionFixture fixture) : IClassFixture<OrdersProjectionFixture>
{
    /// <summary>A scoped miss rereads generation seven and confirms generation eight, not the signed revision.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The generation race witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public async Task ActiveSnapshotReadsGenerationSevenThenConfirmsGenerationEight_Orders(string surface)
    {
        var before = await fixture.ReadRevisionAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        await ExerciseAsync(surface, async (request, context) =>
        {
            if (request.DesiredRevision == 7u)
            {
                // No public operation can atomically pick a particular pair of generations mid-read.
                (await fixture.AdvanceProjectionAsync(context.CancellationToken).ConfigureAwait(false)).ShouldBe(1);
                throw Miss();
            }

            return OrdersLicenseScript.Envelope(29);
        }, (response, reads) =>
        {
            AssertActive(response, surface, 29);
            reads.ShouldBe(1);
            Projection(response, surface)["revision"]!.GetValue<uint>().ShouldBe(checked((uint)before + 1u));
        }, [7u, 8u]).ConfigureAwait(true);
    }

    /// <summary>A clean envelope populates the initial active projection without a reread.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The clean wire projection witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public Task CleanInitialLicenseReturnsActiveProjectionWithoutReread_Orders(string surface) =>
        ExerciseAsync(surface, (_, _) => Task.FromResult(OrdersLicenseScript.Envelope(29)), (response, reads) =>
        {
            AssertActive(response, surface, 29);
            reads.ShouldBe(0);
        }, [7u]);

    /// <summary>The initial scoped forbidden maps to ordinary authorization and never rereads.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The forbidden response witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public Task InitialLicensingForbiddenKeepsOrdinaryAuthorization_Orders(string surface) =>
        ExerciseAsync(surface, (_, _) => throw OrdersLicenseScript.Failure(StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden),
            (response, reads) => AssertFailure(response, reads, 0, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden), [7u]);

    /// <summary>An interrupted Licensing HTTP/2 stream does not permit a reread.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The transport failure witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public Task InitialLicensingTransportFailureIssuesNoReread_Orders(string surface) =>
        ExerciseAsync(surface, (_, context) => AbortStreamAsync(context), (response, reads) => AssertFailure(response, reads, 0), [7u]);

    /// <summary>Any failure confirming the refreshed projection fails the entire HTTP response.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <param name="failure">Confirmation failure mode.</param>
    /// <returns>The confirmation failure witness.</returns>
    [Theory]
    [InlineData("Detail", "Forbidden")]
    [InlineData("Detail", "NotFound")]
    [InlineData("Detail", "Transport")]
    [InlineData("Detail", "EmptyEnvelope")]
    [InlineData("Detail", "TraileredOk")]
    [InlineData("List", "Forbidden")]
    [InlineData("List", "NotFound")]
    [InlineData("List", "Transport")]
    [InlineData("List", "EmptyEnvelope")]
    [InlineData("List", "TraileredOk")]
    [InlineData("Replay", "Forbidden")]
    [InlineData("Replay", "NotFound")]
    [InlineData("Replay", "Transport")]
    [InlineData("Replay", "EmptyEnvelope")]
    [InlineData("Replay", "TraileredOk")]
    public Task ConfirmationFailureFailsWholeResponseWithoutRereadOrPartialBody_Orders(string surface, string failure) =>
        ExerciseAsync(surface, async (request, context) =>
        {
            if (request.DesiredRevision == 7u)
            {
                (await fixture.SetGenerationAsync(8, context.CancellationToken).ConfigureAwait(false)).ShouldBe(1);
                throw Miss();
            }

            return failure switch
            {
                "Forbidden" => throw OrdersLicenseScript.Failure(StatusCode.PermissionDenied, CommerceErrorCodes.Forbidden),
                "NotFound" => throw Miss(),
                "Transport" => await AbortStreamAsync(context).ConfigureAwait(false),
                "EmptyEnvelope" => new GetCurrentLicenseResponse(),
                "TraileredOk" => TraileredOk(context),
                _ => throw new InvalidOperationException("Unknown confirmation failure: " + failure),
            };
        }, (response, reads) => AssertFailure(response, reads, 1), [7u, 8u]);

    /// <summary>Absent and trailered-success envelopes are not mistaken for valid licenses.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <param name="success">The malformed envelope or trailer.</param>
    /// <returns>The malformed success witness.</returns>
    [Theory]
    [InlineData("Detail", "EmptyEnvelope")]
    [InlineData("Detail", "TraileredOk")]
    [InlineData("List", "EmptyEnvelope")]
    [InlineData("List", "TraileredOk")]
    [InlineData("Replay", "EmptyEnvelope")]
    [InlineData("Replay", "TraileredOk")]
    public Task MalformedLicenseSuccessFailsClosedWithoutReread_Orders(string surface, string success) =>
        ExerciseAsync(surface, (_, context) => Task.FromResult(string.Equals(success, "EmptyEnvelope", StringComparison.Ordinal)
            ? new GetCurrentLicenseResponse()
            : TraileredOk(context)), (response, reads) => AssertFailure(response, reads, 0), [7u]);

    /// <summary>Malformed errors cannot authorize the scoped reread on any customer operation.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <param name="defect">The malformed trailer profile.</param>
    /// <returns>The error-trailer witness.</returns>
    [Theory]
    [InlineData("Detail", "Missing")]
    [InlineData("Detail", "Duplicate")]
    [InlineData("Detail", "StatusMismatch")]
    [InlineData("Detail", "StatusMismatchNotFound")]
    [InlineData("Detail", "UnknownCode")]
    [InlineData("Detail", "Malformed")]
    [InlineData("List", "Missing")]
    [InlineData("List", "Duplicate")]
    [InlineData("List", "StatusMismatch")]
    [InlineData("List", "StatusMismatchNotFound")]
    [InlineData("List", "UnknownCode")]
    [InlineData("List", "Malformed")]
    [InlineData("Replay", "Missing")]
    [InlineData("Replay", "Duplicate")]
    [InlineData("Replay", "StatusMismatch")]
    [InlineData("Replay", "StatusMismatchNotFound")]
    [InlineData("Replay", "UnknownCode")]
    [InlineData("Replay", "Malformed")]
    public Task InvalidInitialLicensingTrailersFailClosedWithoutReread_Orders(string surface, string defect) =>
        ExerciseAsync(surface, (_, _) => throw defect switch
        {
            "Missing" => OrdersLicenseScript.Failure(StatusCode.NotFound),
            "Duplicate" => OrdersLicenseScript.Failure(StatusCode.NotFound, CommerceErrorCodes.NotFound, CommerceErrorCodes.NotFound),
            "StatusMismatch" => OrdersLicenseScript.Failure(StatusCode.NotFound, CommerceErrorCodes.Forbidden),
            "StatusMismatchNotFound" => OrdersLicenseScript.Failure(StatusCode.InvalidArgument, CommerceErrorCodes.NotFound),
            "UnknownCode" => OrdersLicenseScript.Failure(StatusCode.NotFound, "some_unknown_code"),
            "Malformed" => OrdersLicenseScript.Failure(StatusCode.NotFound, " Not_Found "),
            _ => new InvalidOperationException("Unknown trailer defect: " + defect),
        }, (response, reads) => AssertFailure(response, reads, 0), [7u]);

    /// <summary>The single real reread preserves a scoped miss without making a confirmation request.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The scoped miss witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public async Task OrdersRereadFailureKeepsOrdinaryMappingWithoutConfirmation_Orders(string surface)
    {
        try
        {
            await ExerciseAsync(surface, async (_, context) =>
            {
                // Reassigning an order is not permitted by the public API; simulate loss of ownership at the reread instant.
                (await fixture.SetSubjectAsync(Guid.NewGuid().ToString("D"), context.CancellationToken).ConfigureAwait(false)).ShouldBe(1);
                throw Miss();
            }, (response, reads) => AssertFailure(response, reads, 1, HttpStatusCode.NotFound, CommerceErrorCodes.NotFound), [7u]).ConfigureAwait(true);
        }
        finally
        {
            (await fixture.RestoreSubjectAsync(CancellationToken.None).ConfigureAwait(true)).ShouldBe(1);
        }
    }

    /// <summary>A real provider exception during the only reread aborts the HTTP projection.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The Orders read failure witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public async Task OrdersRereadProblemFailsClosedWithoutConfirmation_Orders(string surface)
    {
        var connection = fixture.Harness.Postgres.Orders.AdminConnectionString;
        var moved = false;
        try
        {
            await ExerciseAsync(surface, async (request, context) =>
            {
                request.DesiredRevision.ShouldBe(7u);

                // Make the owning database return undefined_table only after the initial projection has completed.
                _ = await Db.ExecuteAsync(connection, "ALTER TABLE orders.\"Orders\" RENAME TO \"FixtureHiddenOrders\"", context.CancellationToken).ConfigureAwait(false);
                moved = true;
                throw Miss();
            }, (response, reads) => AssertFailure(response, reads, 1), [7u]).ConfigureAwait(true);
        }
        finally
        {
            if (moved)
            {
                _ = await Db.ExecuteAsync(connection, "ALTER TABLE orders.\"FixtureHiddenOrders\" RENAME TO \"Orders\"", CancellationToken.None).ConfigureAwait(true);
            }
        }
    }

    /// <summary>An impossible active row with stored zero projects no generation and makes no lookup.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <param name="onReread">Whether the invalid state first appears on the scoped reread.</param>
    /// <returns>The missing generation witness.</returns>
    [Theory]
    [InlineData("Detail", false)]
    [InlineData("Detail", true)]
    [InlineData("List", false)]
    [InlineData("List", true)]
    [InlineData("Replay", false)]
    [InlineData("Replay", true)]
    public Task InvalidActiveDesiredGenerationFailsClosedWithoutLicensingLookup_Orders(string surface, bool onReread) =>
        ExerciseAsync(surface, async (_, context) =>
        {
            (await fixture.SetGenerationAsync(0, context.CancellationToken).ConfigureAwait(false)).ShouldBe(1);
            throw Miss();
        }, (response, reads) => AssertFailure(response, reads, onReread ? 1 : 0), onReread ? [7u] : [], onReread ? 7 : 0);

    /// <summary>A nonactive reread supersedes the active snapshot without licensing confirmation.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The nonactive reread witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public async Task NonactiveRereadReturnsLatestProjectionWithoutConfirmation_Orders(string surface)
    {
        var ct = TestContext.Current.CancellationToken;
        var snapshot = await fixture.ReadProjectionSnapshotAsync(ct).ConfigureAwait(true);
        var refreshedAt = snapshot.UpdatedOn.AddSeconds(2);
        refreshedAt.ShouldNotBe(snapshot.UpdatedOn);
        try
        {
            await ExerciseAsync(surface, async (_, context) =>
            {
                // Flip desired enablement after the initial read, independently of any worker timing.
                (await fixture.RefreshNonactiveProjectionAsync(refreshedAt, context.CancellationToken).ConfigureAwait(false)).ShouldBe(1);
                throw Miss();
            }, (response, reads) =>
            {
                reads.ShouldBe(1);
                var order = Projection(response, surface);
                order["status"]!.GetValue<string>().ShouldBe("pendingReadiness");
                order.AsObject().ContainsKey("license").ShouldBeTrue();
                order["license"].ShouldBeNull();
                order["revision"]!.GetValue<uint>().ShouldBe(checked((uint)snapshot.Revision + 1u));
                DateTimeOffset.Parse(
                    order["updatedAt"]!.GetValue<string>(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind).ShouldBe(refreshedAt);
                if (string.Equals(surface, "Replay", StringComparison.Ordinal))
                {
                    var json = response.Json().AsObject();
                    json.ContainsKey("checkoutUrl").ShouldBeTrue();
                    json["checkoutUrl"].ShouldBeNull();
                }
            }, [7u]).ConfigureAwait(true);
        }
        finally
        {
            (await fixture.RestoreProjectionSnapshotAsync(snapshot, CancellationToken.None).ConfigureAwait(true)).ShouldBe(1);
        }
    }

    /// <summary>Replay preserves the bound intent and never exposes a URL for a paid order.</summary>
    /// <returns>The bound checkout witness.</returns>
    [Fact]
    public Task ReplayForwardsBoundIntentWithNullCheckoutUrl_Orders() =>
        ExerciseAsync("Replay", (_, _) => Task.FromResult(OrdersLicenseScript.Envelope(29)), (response, reads) =>
        {
            AssertActive(response, "Replay", 29);
            reads.ShouldBe(0);
            var json = response.Json().AsObject();
            json.ContainsKey("checkoutUrl").ShouldBeTrue();
            json["checkoutUrl"].ShouldBeNull();
            fixture.Harness.Stripe.CreateCount(fixture.Checkout.OrderId).ShouldBe(1);
        }, [7u]);

    /// <summary>A scoped miss on the initial Orders read remains an ordinary HTTP problem.</summary>
    /// <returns>The authentic Orders problem witness.</returns>
    [Fact]
    public async Task OrdersProblemIsNotRewrittenBeforeLicenseLookup_Orders()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = fixture.Harness.Http();
        var before = fixture.Harness.Licenses.Calls(fixture.Checkout.OrderId).Count;
        var token = await fixture.Harness.CustomerTokenAsync(fixture.Harness.Keycloak.CustomerB, ct).ConfigureAwait(true);
        var response = await http.GetAsync("/v1/commerce/orders/" + fixture.Checkout.OrderId.ToString("D"), token, ct).ConfigureAwait(true);
        AssertFailure(response, 0, 0, HttpStatusCode.NotFound, CommerceErrorCodes.NotFound);
        fixture.Harness.Licenses.Calls(fixture.Checkout.OrderId).Count.ShouldBe(before);
    }

    /// <summary>Caller-supplied tenant headers cannot change either Orders scope or Licensing metadata.</summary>
    /// <param name="surface">Detail, list or idempotent replay.</param>
    /// <returns>The tenant spoofing witness.</returns>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public Task CallerTenantHeaderDoesNotChangeValidatedScope_Orders(string surface) =>
        ExerciseAsync(surface, (_, _) => Task.FromResult(OrdersLicenseScript.Envelope(29)), (response, reads) =>
        {
            AssertActive(response, surface, 29);
            reads.ShouldBe(0);
            response.Body.ShouldNotContain(fixture.Harness.Keycloak.TenantTwoId.ToString("D"));
        }, [7u], spoofTenant: true);

    private static RpcException Miss() => OrdersLicenseScript.Failure(StatusCode.NotFound, CommerceErrorCodes.NotFound);

    private static GetCurrentLicenseResponse TraileredOk(ServerCallContext context)
    {
        OrdersLicenseScript.AddTrailers(context.ResponseTrailers, [CommerceErrorCodes.Forbidden]);
        return OrdersLicenseScript.Envelope(29);
    }

    private static Task<GetCurrentLicenseResponse> AbortStreamAsync(ServerCallContext context)
    {
        context.GetHttpContext().Abort();
        throw OrdersLicenseScript.Failure(StatusCode.Unavailable);
    }

    private static string Header(OrdersLicenseScript.LicenseCall call, string key) =>
        call.Metadata.Single(header => string.Equals(header.Key, key, StringComparison.Ordinal)).Value;

    private async Task ExerciseAsync(
        string surface,
        Func<GetCurrentLicenseRequest, ServerCallContext, Task<GetCurrentLicenseResponse>> reply,
        Action<ApiResponse, int> assert,
        uint[] expectedGenerations,
        int startingGeneration = 7,
        bool spoofTenant = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = fixture.Harness;
        var checkout = fixture.Checkout;
        (await fixture.SetGenerationAsync(startingGeneration, ct).ConfigureAwait(false)).ShouldBe(1);
        var firstLookup = 0L;
        var before = harness.Licenses.Calls(checkout.OrderId).Count;
        harness.Licenses.OnLookup(checkout.OrderId, (request, context) =>
        {
            _ = Interlocked.CompareExchange(ref firstLookup, harness.Store.Sequence, comparand: 0);
            return reply(request, context);
        });
        var token = await fixture.TokenAsync(ct).ConfigureAwait(false);
        using var http = harness.Http();
        var headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = checkout.IdempotencyKey };
        if (spoofTenant)
        {
            var foreign = harness.Keycloak.TenantTwoId.ToString("D");
            headers.Add("X-Tenant-Id", foreign);
            headers.Add(CommerceAuth.TenantMetadataKey, foreign);
            headers.Add(CommerceAuth.TenantBindingMetadataKey, foreign);
        }

        var response = surface switch
        {
            "Detail" => await http.SendAsync(HttpMethod.Get, "/v1/commerce/orders/" + checkout.OrderId.ToString("D"), token, body: null, ct, headers).ConfigureAwait(false),
            "List" => await http.SendAsync(HttpMethod.Get, "/v1/commerce/orders?limit=2", token, body: null, ct, headers).ConfigureAwait(false),
            "Replay" => await http.PostAsync("/v1/commerce/orders", token, new JsonObject { ["basketRevision"] = checkout.BasketRevision }, ct, headers).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(surface)),
        };
        var calls = harness.Licenses.Calls(checkout.OrderId).Skip(before).ToArray();
        calls.Select(call => call.Request.DesiredRevision).ShouldBe(expectedGenerations);
        foreach (var call in calls)
        {
            var tenant = fixture.TenantId.ToString("D");
            call.Request.TenantId.ShouldBe(tenant);
            call.Request.OrderId.ShouldBe(checkout.OrderId.ToString("D"));
            call.Request.SubscriptionId.ShouldBe(checkout.SubscriptionId.ToString("D"));
            Header(call, CommerceAuth.TenantBindingMetadataKey).ShouldBe(tenant);
            Header(call, CommerceAuth.OrderBindingMetadataKey).ShouldBe(call.Request.OrderId);
            Header(call, CommerceAuth.SubscriptionBindingMetadataKey).ShouldBe(call.Request.SubscriptionId);
            Header(call, CommerceAuth.DesiredRevisionBindingMetadataKey).ShouldBe(call.Request.DesiredRevision.ToString(CultureInfo.InvariantCulture));
            var authorization = Header(call, "authorization");
            authorization.ShouldStartWith("Bearer ");
            var workload = new JsonWebToken(authorization[7..]);
            workload.Azp.ShouldBe(harness.Keycloak.OrdersWorkloadClientId);
            workload.Audiences.ShouldContain(CommerceAuth.LicensingGrpcAudience, StringComparer.Ordinal);
        }

        var reads = firstLookup == 0 ? 0 : harness.Store.CorrelatedReads(firstLookup, checkout.OrderId, OrdersStoreObserver.OrdersTable)
            .Count(read => read.CommandText.Contains("SubjectId", StringComparison.Ordinal));
        assert(response, reads);
    }

    private void AssertActive(ApiResponse response, string surface, uint signedRevision)
    {
        var order = Projection(response, surface);
        order["status"]!.GetValue<string>().ShouldBe("active");
        order["orderId"]!.GetValue<string>().ShouldBe(fixture.Checkout.OrderId.ToString("D"));
        order["subscriptionId"]!.GetValue<string>().ShouldBe(fixture.Checkout.SubscriptionId.ToString("D"));
        order["offerId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.SharedOfferId);
        order["productFamilyId"]!.GetValue<string>().ShouldBe(CommerceTestConfiguration.FixtureProductFamilyId);
        var envelope = OrdersLicenseScript.Envelope(signedRevision).License;
        var license = order["license"].ShouldNotBeNull();
        license["document"]!.GetValue<string>().ShouldBe(envelope.Document);
        license["keyId"]!.GetValue<string>().ShouldBe(envelope.KeyId);
        license["revision"]!.GetValue<uint>().ShouldBe(envelope.Revision);
        DateTimeOffset.Parse(license["expiresAt"]!.GetValue<string>(), CultureInfo.InvariantCulture).ShouldBe(envelope.ExpiresAt.ToDateTimeOffset());
        order.AsObject().ContainsKey("desiredRevision").ShouldBeFalse();
        if (string.Equals(surface, "List", StringComparison.Ordinal))
        {
            var sibling = response.Json()["items"]!.AsArray().Single(item =>
                string.Equals(item?["orderId"]?.GetValue<string>(), fixture.SiblingCheckout.OrderId.ToString("D"), StringComparison.Ordinal));
            sibling!["status"]!.GetValue<string>().ShouldBe("active");
            sibling["subscriptionId"]!.GetValue<string>().ShouldBe(fixture.SiblingCheckout.SubscriptionId.ToString("D"));
        }
    }

    private JsonNode Projection(ApiResponse response, string surface)
    {
        response.Status.ShouldBe(string.Equals(surface, "Replay", StringComparison.Ordinal) ? HttpStatusCode.Created : HttpStatusCode.OK, response.Body);
        var json = response.Json();
        return surface switch
        {
            "List" => json["items"]!.AsArray().Single(item => string.Equals(item?["orderId"]?.GetValue<string>(), fixture.Checkout.OrderId.ToString("D"), StringComparison.Ordinal))!,
            "Replay" => json["order"]!,
            _ => json,
        };
    }

    private void AssertFailure(ApiResponse response, int reads, int expectedReads, HttpStatusCode expected = HttpStatusCode.ServiceUnavailable,
        string code = CommerceErrorCodes.DependencyUnavailable)
    {
        response.Status.ShouldBe(expected, response.Body);
        response.Code().ShouldBe(code);
        response.IsProblem().ShouldBeTrue();
        response.Body.ShouldNotContain(fixture.Checkout.OrderId.ToString("D"));
        response.Body.ShouldNotContain(fixture.Checkout.SubscriptionId.ToString("D"));
        response.Body.ShouldNotContain(fixture.SiblingCheckout.OrderId.ToString("D"));
        response.Body.ShouldNotContain(fixture.SiblingCheckout.SubscriptionId.ToString("D"));
        response.Json()["order"].ShouldBeNull();
        response.Json()["items"].ShouldBeNull();
        response.Json()["license"].ShouldBeNull();
        response.Json()["checkoutUrl"].ShouldBeNull();
        reads.ShouldBe(expectedReads);
    }
}
