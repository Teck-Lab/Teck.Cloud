using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Persistence.Database;

namespace SharedKernel.Infrastructure.UnitTests;

/// <summary>A write context whose EF registration is never resolved; the type only satisfies the foundation constraint.</summary>
/// <param name="options">The provider options used by the base context.</param>
internal sealed class MessagingProbeWriteDbContext(DbContextOptions<MessagingProbeWriteDbContext> options)
    : WriteDbContext(options, new OperationContext(), null!, null!);
