# Tasks

## 1. Commerce integration harness port-race repair

One implementation unit, Bug / Commerce / M / Medium. One owning author and independent reviewer; no new work split or prerequisite child. Begin only after independent review and approval of the exact plan and release of the work. Start a dedicated repair branch from the verified live `integration/teccl-10-commerce` tip; the planning branch is not the repair base. Fixture paths are relative to `tests/integration/Commerce.IntegrationTests`.

- [ ] 1.1 Migrate ordinary gateway, Stripe and edge-stub listeners to actual port-zero binds and post-start discovery; prove existing gateway, Stripe and edge tests (R3).
- [ ] 1.2 Add the fixture-owned, exclusive loopback binding and Kestrel transport adapter for restartable endpoints; prove distinct actual endpoints and direct document admission (R2/R3).
- [ ] 1.3 Add cancelable generation accept leases, rejection during stop, and final disposal; prove cancellation and refusal after final disposal without loss of an independent listener (R2). Drain the retained listener to WouldBlock before accepting for the replacement; synchronize a queued stopped request, prove no replacement handler hit, then prove a fresh request succeeds.
- [ ] 1.4 Wire stable Orders HTTP/gRPC and Licensing gRPC addresses into `CommerceStack`, dependency-only and auxiliary startup, and all `CommerceHost` restart and cleanup paths; prove concurrent real stacks, original replay, and existing static startup controls (R2/R3).
- [ ] 1.5 Move the real-to-scripted Licensing swap to the same owned listener; prove 403 and 503 plus unchanged gRPC call counts in `CommerceYarpLicenseContractTests` (R3).
- [ ] 1.6 Migrate catalogue TLS/public address discovery and actual reload probe binding; prove private TLS/Host controls, HTTP/2 document policy and fail-closed reload (R3).
- [ ] 1.7 Use the Docker-assigned broker mapping and in-container RabbitMQ application stop/start at that mapping; prove `PlacementDurabilityTests.StalledBrokerDeliveryKeepsCustomerUnreadyUntilRecovery` with a real outage, then delivery recovery (R3).
- [ ] 1.8 Delete `Infrastructure/FreePort.cs`, prove all references are gone, and check the exact changed paths and unchanged test/CI selection (R1).
- [ ] 1.9 Run the R2 regressions and existing R3 scenarios as specified in the verification plan; record exact revision, commands, results, original replay outcome, and unrelated failures separately. Run managed full-baseline preflight before source/test publication (R4). Verify all seven of the disposed stack's container IDs are absent while the peer remains up, and check package-matched Chromium before local preflight.
- [ ] 1.10 Publish one focused repair PR into `integration/teccl-10-commerce` referencing #21; independently review that candidate and require passing selected checks and applicable branch rules. Verify the squash landing SHA/tree, reuse CI on identical tested inputs, and preserve the parent PR's own required checks and assembled acceptance (R4).
