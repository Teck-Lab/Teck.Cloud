using ErrorOr;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Baskets.Specifications;
using Teck.Cloud.Commerce.Orders.Application.Catalog;
using Teck.Cloud.Commerce.Orders.Application.Orders.Mapping;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;

namespace Teck.Cloud.Commerce.Orders.Application.Baskets.Features.PutBasket.V1;

/// <summary>Basket mutation handler.</summary>
public static class PutBasketHandler
{
    /// <summary>Handles the bucket mutation inside the caller's transaction.</summary>
    /// <param name="command">The command.</param>
    /// <param name="baskets">The tracked basket repository.</param>
    /// <param name="catalog">The server catalog.</param>
    /// <param name="unitOfWork">The save boundary.</param>
    /// <param name="clock">The application clock.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The updated basket, or a stable error.</returns>
    public static Task<ErrorOr<BasketDto>> HandleAsync(
        PutBasketCommand command,
        IGenericWriteRepository<Basket, Guid> baskets,
        CatalogService catalog,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return HandleCoreAsync(command, baskets, catalog, unitOfWork, clock, cancellationToken);
    }

    private static async Task<ErrorOr<BasketDto>> HandleCoreAsync(
        PutBasketCommand command,
        IGenericWriteRepository<Basket, Guid> baskets,
        CatalogService catalog,
        IUnitOfWork unitOfWork,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var basket = await baskets.LoadForUpdateAsync(
            new BasketBySubjectSpecification(command.TenantId, command.SubjectId),
            cancellationToken).ConfigureAwait(false);
        if (command.OfferId is null)
        {
            if (basket is null)
            {
                return command.ExpectedRevision == 0
                    ? new BasketDto(Selection: null, Revision: 0, Total: null)
                    : BasketErrors.StaleRevision;
            }

            var cleared = basket.Clear(command.ExpectedRevision, now);
            return cleared.IsError
                ? cleared.FirstError
                : await SaveAsync(basket, unitOfWork, cancellationToken).ConfigureAwait(false);
        }

        if (basket is null && command.ExpectedRevision != 0)
        {
            return BasketErrors.StaleRevision;
        }

        var canonical = BasketSelection.Create(command.OfferId, command.AddOnCodes);
        if (canonical.IsError)
        {
            return canonical.FirstError;
        }

        var resolved = catalog.Resolve(canonical.Value, command.TenantId);
        if (resolved.IsError)
        {
            return resolved.FirstError;
        }

        var isNew = basket is null;
        basket ??= Basket.CreateEmpty(command.TenantId, command.SubjectId);
        var replaced = basket.Replace(canonical.Value, resolved.Value.Total, command.ExpectedRevision, now);
        if (replaced.IsError)
        {
            return replaced.FirstError;
        }

        if (isNew)
        {
            await baskets.AddAsync(basket, cancellationToken).ConfigureAwait(false);
        }

        return await SaveAsync(basket, unitOfWork, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ErrorOr<BasketDto>> SaveAsync(
        Basket basket,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        try
        {
            _ = await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return OrderProjection.Basket(basket);
        }
        catch (DbUpdateConcurrencyException)
        {
            return DiscardConflictingWrite(basket, unitOfWork);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException conflict
            && string.Equals(conflict.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal)
            && string.Equals(conflict.ConstraintName, "IX_Baskets_TenantId_SubjectId", StringComparison.Ordinal)
            && string.Equals(conflict.SchemaName, "orders", StringComparison.Ordinal)
            && string.Equals(conflict.TableName, "Baskets", StringComparison.Ordinal))
        {
            return DiscardConflictingWrite(basket, unitOfWork);
        }
    }

    private static ErrorOr<BasketDto> DiscardConflictingWrite(Basket basket, IUnitOfWork unitOfWork)
    {
        // The transactional handler saves again after returning the v1 error.
        if (unitOfWork is DbContext context)
        {
            context.Entry(basket).State = EntityState.Detached;
        }

        return BasketErrors.StaleRevision;
    }
}
