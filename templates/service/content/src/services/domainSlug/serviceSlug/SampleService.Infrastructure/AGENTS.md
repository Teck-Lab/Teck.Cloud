# SampleService Infrastructure

Conventional stores are registered through `DependencyInjection.cs` using ServiceScan with explicit assembly and type filters; keep connection-specific contexts, explicitly routed repositories, data sources, factories and provider wiring manual. Use SampleServiceWriteDbContext for migrations and tracked changes. SampleServiceReadDbContext can use the configured replica. Keep separate mappings in Database/Configurations/Read and Write. Review `docs/shared-kernel/runtime.md` before adding clients or messaging. Follow `docs/development/validation.md` for consumer validation and explicit dead-letter/retry classification.

Follow `docs/development/database-migrations.md`. Scaffold migrations with the write
context. Never edit generated files or add custom migration SQL. Let Wolverine
provision its own storage during `--migrate`.

Use C# and EF Core first. Database logic exceptions require evidence of the EF
limitation and explicit human owner approval before implementation.
