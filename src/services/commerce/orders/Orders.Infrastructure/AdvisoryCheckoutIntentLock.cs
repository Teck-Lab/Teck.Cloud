using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;

namespace Teck.Cloud.Commerce.Orders.Infrastructure;

/// <summary>Process-independent PostgreSQL advisory locks for one checkout intent scope.</summary>
/// <param name="context">The Orders write context whose active transaction holds the lock.</param>
public sealed class AdvisoryCheckoutIntentLock(OrdersWriteDbContext context) : Application.Orders.Checkout.ICheckoutIntentLock
{
    /// <inheritdoc/>
    public Task AcquireAsync(string tenantId, string subjectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The checkout intent lock requires an active Orders write transaction.");
        }

        var key = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(tenantId + "\u001F" + subjectId)));
        return context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({key})",
            cancellationToken);
    }
}
