# SampleService Application

Keep each command or query with its validator and static handler under its capability. Public sealed validators own deterministic input rules beside their message; keep shared external-event validators in the consuming capability's `EventHandlers/IntegrationEvents` area. Do not duplicate tenant authority or Domain invariants. Use `docs/development/validation.md` and `docs/architecture/messaging.md`. Check actor ownership as well as tenant scope before accessing data.
