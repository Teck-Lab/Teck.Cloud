## Design

Use one bounded Aspire lifecycle for the shared alpha and beta data. Verify ordinary permissions, administrator access, suspension and stale assurance in order. Separate concurrent tests would race on suspension. Preserve the real gateway and provider. Assert the signed-out destination and response, cookie removal and a fresh login prompt. Keep OAuth codes, form bodies and cookies out of artifacts. Revert the test change to restore separate lifecycles.

## Verification plan

Build the identity project with the pinned SDK. Run Application E2E on the PR merge candidate with Chromium, Docker and Redis networking. Check both customer and administrator sessions and all tenant assertions in the same journey. On failure inspect the runner's sanitized navigation evidence.
