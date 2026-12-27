# Tasks

> [#140](https://github.com/Teck-Lab/Teck.Cloud/pull/140) merged with the
> SharedKernel integration job and both required gates passing. The canonical
> specification already exists. Do not apply the added requirements again.
> The harness result does not establish timeout causality or the separate
> handoff in section 2. Keep that distinction when closing the record.

Standalone outcome: **Bug / Infrastructure / S / Medium**. Teck Lab Remote assigns one `implementer` (Sol 6.2 high) after Dijkstra's independent Plan Review. No child issues or integration branch: changes to the helper and its regression evidence land atomically. Use the reviewed OpenSpec revision on the planning branch as input, then the authorized same-repository delivery branch and one PR to `main` for [Teck.Cloud #139](https://github.com/Teck-Lab/Teck.Cloud/issues/139). This work does not wait on PR #88 or Worker Capacity fixtures.

## 1. Native error evidence (criteria 1 and 2)

- [x] 1.1 Add focused Shouldly regression cases to `tests/integration/SharedKernel.Infrastructure.IntegrationTests/KeycloakMfaTests.cs`. On a real owned Chromium page with an observable nonmatching realm page, shorten only that test page's default wait after navigation. Assert a timeout, the fixed native-error stage, allowlisted final path, attributable response evidence when observed, and no raw values or inner exception. Exercise the missing-evidence/closed page case and require unavailable fields rather than invented evidence. Use synthetic markers in inputs and check the emitted exception, not the source. Run the new methods against the baseline helper to show behavioral RED.
- [x] 1.2 Cover already-canceled and in-flight caller cancellation using owned tokens. For in-flight proof, synchronize on an observable predicate evaluation on the controlled page before canceling, not a sleep. Assert cancellation instead of sanitized failure, no page closure on the pre-canceled call, and closure/drain when canceled in flight. Bound cleanup independently. Run the focused cases to show behavioral RED without canceling the xUnit runner.
- [x] 1.3 Implement the minimal wrapper in `tests/integration/SharedKernel.Infrastructure.IntegrationTests/KeycloakBrowser.cs` per `design.md`, using the existing linked-token, browser-action, boundary and safe failure patterns. No readiness network probe for this stage; other stages retain their evidence. Preserve the dual predicate, default deadline, independent callback rejection and failure category. Run the focused class command below once on the final candidate for GREEN, including all new cases, `WebAuthnEnrollmentAndFreshSessionStepUpWork` (must execute and pass without skip), the other native-error callers and the existing sign-in diagnostic cases. Do not remove any credential-removal, assurance or script-error assertions.

### Focused prerequisite and check commands

Run in the candidate checkout with Node 24, Bun from the pinned workspace range, .NET SDK 11.0.101, Docker/Testcontainers and authorized DHI access. Allow the local checkout's existing image builder to prepare and verify its own Keycloak image; no shared instance or `GITHUB_ACTIONS` override. The hosted SharedKernel job is the existing positive and negative test surface when local browser installation or registry access is unavailable (record the missing local proof; require actual hosted execution, not a readiness check).

```bash
bun install --frozen-lockfile
d=tests/integration/SharedKernel.Infrastructure.IntegrationTests
p="$d/SharedKernel.Infrastructure.IntegrationTests.csproj"
c=SharedKernel.Infrastructure.IntegrationTests.KeycloakMfaTests
dotnet restore Teck.Cloud.slnx --locked-mode
dotnet build "$p" -c Release --no-restore
pwsh "$d/bin/Release/net11.0/playwright.ps1" install chromium
dotnet test --project "$p" -c Release --no-build --no-restore -- \
  --filter-class "$c" --minimum-expected-tests 1
```

If system libraries are missing, use the repository-documented Playwright `install --with-deps chromium` on an authorized worker. For the individual RED controls, add `--filter-method "$c.<method>"` to the test command. Check that the selected methods actually ran; the minimum-count argument is only a zero-result guard. Record candidate SHA, selected cases, counts and sanitized outcomes. Run the repository's affected Nx checks for the delivery diff; coverage is optional.

## 2. Standalone CI and disposition (criterion 3)

- [ ] 2.1 Open the standalone PR through GitHub App MCP with `Fixes #139` and link only its owning Maintenance issue. Preserve native auto-completion. Review the exact PR head and `main` target with the independent reviewer. Coordination confirms that the SharedKernel integration matrix job actually passes, plus all selected checks and both required gates. An empty, skipped or timed-out job is not evidence; obtain fresh review and checks for a changed head or target. Queue the approved full SHA for squash and let both gates verify the merge-group commit.
- [ ] 2.2 Record the harness repair and required CI evidence separately from timeout causality. If the original cause becomes reproducible, capture the smallest faithful evidence, correct it within the authorized scope (route any material scope change back through planning) and require fresh CI. If evidence identifies an infrastructure fault, record the exact failed run/job and corroboration, the infrastructure owner and the authorized route to fresh required CI. No unchanged retry or inference from a clean isolated run. Coordination hands the accepted disposition to the dependent issue; no write to #88 or resumption of Worker Capacity work belongs in this delivery.

## Workflow follow-up

- Sync/archive approved behavior on the delivery branch in the repair PR per repository OpenSpec policy and strictly validate before final review. No coverage baseline, deployment or new CI infrastructure.
