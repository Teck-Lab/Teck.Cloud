using ErrorOr;
using NSubstitute;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Proves discovery operations share one deadline across directory enumeration and downstream work.</summary>
public sealed class OrdersDiscoveryDeadlineTests
{
    /// <summary>Name search bounds Keycloak enumeration by the shared deadline and returns one sanitized error.</summary>
    /// <returns>The enumeration deadline assertion task.</returns>
    [Fact]
    public async Task NameSearchDeadlineCoversDirectoryEnumerationWithoutPartialResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Substitute.For<IStaffOrganizationDirectory>();
        CancellationToken observed = default;
        _ = directory.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(callInfo =>
        {
            observed = callInfo.Arg<CancellationToken>();
            return WaitForCancellationAsync(observed);
        });
        var service = new SearchAdminOrganizationsService(directory, Substitute.For<IStaffDiscoveryCursorCodec>());

        var result = await service.ExecuteAsync(
            new StaffCursorIdentity("issuer", "subject"),
            "deadline",
            25,
            cursor: null,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(true);

        result.IsError.ShouldBeTrue();
        result.Errors.Count.ShouldBe(1);
        result.FirstError.Code.ShouldBe(CommerceErrorCodes.DependencyUnavailable);
        observed.CanBeCanceled.ShouldBeTrue();
        observed.IsCancellationRequested.ShouldBeTrue();
        _ = await directory.Received(1).ListActiveAsync(Arg.Any<CancellationToken>()).ConfigureAwait(true);
    }

    private static async Task<ErrorOr<IReadOnlyList<StaffOrganization>>> WaitForCancellationAsync(
        CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        return Array.Empty<StaffOrganization>();
    }
}
