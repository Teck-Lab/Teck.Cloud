# Tests: choose the smallest real boundary

Read [testing](../docs/testing.md) and [test tooling](../docs/test-tooling.md) when
adding/changing a suite. Follow the child AGENTS.md for the lane being edited.

- Unit and architecture: test. Integration: test:integration. Application E2E:
  test:e2e. Deployed Kubernetes: test:kubernetes. Use repository Nx/Bun commands.
- Work RED/GREEN at the smallest real boundary that exposes the defect. Never
  boot Aspire in the service-integration lane. Use Aspire for assembled
  application E2E and for the Aspire/KIND disposable cluster in Kubernetes E2E;
  use KIND only for deployed behavior. Do not use mocks or projections as proof
  of durable delivery, authorization, tenant isolation or replica behavior.
- Reuse xUnit v3 fixtures and their async lifecycle, Shouldly for assertions,
  NSubstitute at unit-test interface boundaries, and the existing fixture generators.
  Keep assertion-relevant IDs/permissions/time/boundaries explicit; local seeds
  and isolated resource identities must remain safe under parallel execution.
- Keep xUnit/MTP and coverlet.MTP aligned. Do not add legacy VSTest/collector
  packages or relax analyzers for tests.
- Follow current [coverage guidance](../docs/coverage.md) before baseline changes.
  The [proposed coverage worker failure handling](../docs/test-tooling.md#proposed-coverage-worker-failures)
  does not replace it. Compare equivalent full scope; never lower baselines. Do
  not skip or narrow tests, exclude code or remove assertions to obtain a pass
  or meet a timing target.
- New features need actual behavioral tests. Name missing prerequisites and the
  proof they block; readiness or an empty runner result is not acceptance evidence.
- Mobile testing remains undecided.
