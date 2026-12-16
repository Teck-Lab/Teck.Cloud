# Tasks

## 1. Commerce integration harness port-race repair

One implementation unit, Bug / Commerce / M / Medium. One owning author and independent reviewer; no new work split or prerequisite child. Begin only after independent review and approval of the exact plan and release of the work. Start a dedicated repair branch from the verified live `integration/teccl-10-commerce` tip; the planning branch is not the repair base. Fixture paths are relative to `tests/integration/Commerce.IntegrationTests`.

- [ ] 1.1 Migrate ordinary gateway, Stripe and edge-stub listeners to actual port-zero binds and post-start discovery; prove existing gateway, Stripe and edge tests (R3).
- [ ] 1.2 Use the stock Kestrel socket transport for the three stack-owned stable binds and the auxiliary Orders pair. Limit the test adapter to exclusive bind ownership and serialized generation leases (R2/R3).
- [ ] 1.3 Wire those endpoints through the real Orders/Licensing build hooks, dependency-only and auxiliary startup, and all `CommerceHost` restart and cleanup paths. Keep actual local endpoint checks and first-start refusal (R2/R3).
- [ ] 1.4 Use the same scoped lease for real-to-scripted-to-real Licensing and Orders swaps; retain the `CommerceYarpLicenseContractTests` and `LicensingGenerationTests` status, trailer, grant and call-count checks (R3).
- [ ] 1.5 Add one two-stack lifecycle regression for concurrent routing, isolation, downtime, same-address recovery and teardown. Check fixture-owned Docker IDs by identity, not count; no queue-mechanics test (R2).
- [ ] 1.6 Migrate catalogue TLS/public address discovery and actual reload probe binding; prove private TLS/Host controls, HTTP/2 document policy and fail-closed reload (R3).
- [ ] 1.7 Use the Docker-assigned broker mapping and in-container RabbitMQ application stop/start at that mapping; prove `PlacementDurabilityTests.StalledBrokerDeliveryKeepsCustomerUnreadyUntilRecovery` with a real outage, then delivery recovery (R3).
- [ ] 1.8 Delete `Infrastructure/FreePort.cs`, prove all references are gone, and check the exact changed paths and unchanged test/CI selection (R1).
- [ ] 1.9 Run managed full-baseline preflight before source/test publication (R4); check package-matched Chromium first. Use the named R2/R3 tests for missing evidence or focused diagnosis as specified in the verification plan. Record exact revision, commands, results, original replay outcome, and unrelated failures separately.
- [ ] 1.10 Publish one focused repair PR into `integration/teccl-10-commerce` referencing #21; independently review that candidate and require passing selected checks and applicable branch rules. Verify the squash landing SHA/tree, reuse CI on identical tested inputs, and preserve the parent PR's own required checks and assembled acceptance (R4).
