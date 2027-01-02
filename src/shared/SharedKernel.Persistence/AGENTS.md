# SharedKernel.Persistence: storage and caching adapters

Read [shared runtime](../../../docs/shared-kernel/runtime.md) before persistence wiring,
[specifications](../../../docs/architecture/specifications.md) for repository execution, and
[multi-tenancy](../../../docs/architecture/multi-tenancy.md) for scope/filter changes.

- Read contexts use untracked queries and save guards. Use read-only database
  credentials when a separate read connection is configured. Write repositories
  load tracked aggregate roots. Register rich write aggregates and light read
  projections separately with AddWriteRepository and AddReadRepository. Preserve
  query filters on both sides; specifications cannot override tenant isolation or
  tracking ownership.
- Unique lookups use single-result specifications and reject duplicate matches;
  Take(1) must not hide duplicates. Unsupported post-processing fails explicitly.
- IUnitOfWork and repositories share the scoped WriteDbContext. Wolverine Eager
  middleware owns handler transaction/outbox completion. Outside handlers use the
  official scoped outbox path; do not add an independently committing adapter.
- Finbuckle enforces shared-database row scope; Wolverine carries envelope identity.
  Do not stack Wolverine conjoined EF stamping onto this context profile.
- Service-owned EF mappings use Shared/Read/Write configuration folders and the
  corresponding ModelConfigurationFilters; the write context alone owns migrations.
- Concrete models and migrations remain service-owned. PostgreSQL is tested;
  other providers require their own real query/transaction/migration evidence.
- For caches/locks read [caching](../../../docs/shared-kernel/caching.md) and
  [Redis Sentinel](../../../docs/platform/redis-sentinel.md). Runtime Redis uses Sentinel,
  shared async connections, published MemoryPack/backplane/locker adapters and
  versioned tenant-aware namespaces. Standalone Redis is for isolated tests.
- Cache detached projections, bound TTLs and invalidate after commit. Redis locks
  and invalidation are not atomic with the database or final authorization.
- Verify storage/filter/outbox/cache effects with Testcontainers integration tests,
  including cross-tenant rejection and rollback, rather than mocked DbContext.

Follow [database migrations](../../../docs/development/database-migrations.md).
Scaffold from the write context. Never edit EF output or add migration SQL.
Wolverine provisions its storage during `--migrate`. Keep DDL out of normal startup.
