# Proposal

## Why

Commerce integration coverage failed during `CommerceStack.StartAsync` in `LegacyDesiredBrokerAndPersistedStateOutboxRecoverAcrossRestartConsumeOnce`: the stack could not bind `127.0.0.1:32801`. `FreePort.Next()` closes the socket before its consumer binds, leaving a race; the competing listener is unknown.

## What Changes

- **R1 — Remove the race.** Delete `FreePort` and migrate every caller. Let the actual listener bind port zero where possible; keep ownership of the exact bound socket where a peer requires its address before startup or through restart. Discover Docker-assigned RabbitMQ mappings after startup.
- **R2 — Prove ownership.** Exercise independent Commerce stacks starting concurrently, stopping and restarting hosts at their original advertised addresses, and releasing their own resources without disrupting their peer. A connection already in the stopped listener's backlog never reaches the replacement host; final teardown removes the stack's seven owned containers by ID.
- **R3 — Preserve existing proof.** Keep real HTTP/1, HTTP/2 gRPC, gateway forwarding, catalogue TLS/isolation, Stripe and RabbitMQ and restart/replay semantics. Report the unrelated Keycloak `ERR_NETWORK_CHANGED` separately.
- **R4 — Preserve coverage and delivery gates.** Use normal managed-child coverage preflight, independent review and required CI on the exact candidate into `integration/teccl-10-commerce`. Use the locked Playwright Chromium runtime before local full-baseline preflight.

## Capabilities

### New Capabilities

None. R1-R4 are test-infrastructure deliverables, not product requirements.

### Modified Capabilities

None. No public contract or runtime production behavior changes; no behavior spec delta.

## Impact

`tests/integration/Commerce.IntegrationTests` in Teck-Lab/Teck.Cloud, plus a raised coverage baseline only if required. One author and one repair PR targeting the existing Commerce integration branch; no new stage, API, production migration, workflow, deployment, or change to the integration PR. [Commerce outcome](https://github.com/Teck-Lab/Teck.Cloud/issues/21) and [coverage failure](https://github.com/Teck-Lab/Teck.Cloud/actions/runs/49666641327/job/152980965446).
