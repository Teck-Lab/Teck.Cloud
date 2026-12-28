## Context

The same Host runs normally or with `--migrate`. The latter receives a primary connection only. See docs/architecture/service-structure.md and the service Infrastructure instructions.

## Goals / Non-Goals

Preserve business migration IDs and data-only repairs. Keep ordinary startup DDL-free. No automatic database reset, broker startup, or second schema generator.

## Decisions

Use EF Core scaffolding against the real write contexts. Use database-scoped PostgreSQL logins for runtime and migration jobs. Keep the primary connection, advisory lock and history schema resolution. Leave migration IDs to EF. Use explicit JasperFx resource setup on a migration-only host with the same Wolverine PostgreSQL storage profile as runtime. Do not copy Wolverine DDL into EF or record new messaging migrations in EF history.

## Risks / Trade-offs

Scaffold the original Orders text types and index names first, then apply the current write model with a forward migration. Take a backup and plan for table locks. Overlong data must abort the transition without truncation. Correct the data before retrying. Roll back the application separately. Do not reverse checkout data repairs or drop in-flight messages.

## Verification plan

For each service check the EF snapshot against the actual write model. Run both migration entrypoints on PostgreSQL, verify their business tables and inbox/outbox, and rerun over populated stores. Exercise the normal restricted-login startup in Commerce integration CI.
