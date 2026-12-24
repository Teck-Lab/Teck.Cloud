# Optional coverage reports

Unit, integration and affected UI tests remain required. CI runs them without
coverage instrumentation. Local publication, PR review and merging do not
require a coverage report, a receipt or a baseline update. Coverage changes
alone do not block delivery.

## Local diagnostics

- For .NET, `bun run coverage` runs the existing full diagnostic with coverlet.MTP.
  `bun run coverage:incremental` can reuse local reports for unchanged inputs.
  The optional diagnostic still compares the recorded assembly baselines and
  can exit nonzero on a difference. Inspect `.artifacts/coverage/summary.json`.
  Never use that exit code as a publication check or automatically edit baselines.
- For shared web components, use `bun test --coverage src/packages/ui` if a
  report would help. The regular `ui:test` target runs the tests without it.

Compare equivalent scopes and inspect untested behavior. A report never
substitutes for an executed test or the acceptance checks in [CI](../delivery/ci.md).
