# Tests: choose the smallest real boundary

Read [testing](../docs/testing/strategy.md) and [test tooling](../docs/testing/tooling.md) when
adding/changing a suite. Follow the child AGENTS.md for the lane being edited.

- Follow [agent verification](../AGENTS.md#agent-verification). Use
  `bun run nx run <project>:test` for affected unit and frontend projects and
  `bun run nx run <project>:test:integration` for service integration.
  Architecture projects also expose `test`, so avoid unfiltered test commands.
- CI runs selected `test:e2e` and `test:kubernetes` targets. The
  [Stripe sandbox workflow](../.github/workflows/stripe-sandbox.yml) requires
  manual dispatch on `main`. Do not assume a green PR exercised it.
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
- [Coverage reports](../docs/testing/coverage.md) are optional. Never skip or narrow tests
  or remove assertions to obtain a pass or meet a timing target.
- New features need actual behavioral tests. Name missing prerequisites and the
  proof they block; readiness or an empty runner result is not acceptance evidence.
  Exercise validation and failure translation at the smallest real boundary:
  rejected inputs before handler or protected reads, admitted controls, complete
  public error lists through gateways, and broker retry/dead-letter outcomes
  without partial writes. Do not add wiring or source-text tests.
- Mobile testing remains undecided.
