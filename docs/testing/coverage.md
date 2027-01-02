# Optional coverage reports

Unit, integration and affected UI tests remain required. CI runs them without
coverage instrumentation. Local publication, PR review and merging do not
require a coverage report, a receipt or a baseline update. Coverage changes
alone do not block delivery.

## Local diagnostics

On a shared Linux worker with `TECK_HEAVY_TEST_LOCK`, integration coverage
and the Commerce browser journey wait for the same exclusive slot as the
worker's .NET integration and E2E targets. Waiting has a one-hour limit and
does not consume the per-test deadline. External job timeouts still apply.
Unit projects run independently. Leave the variable unset on ordinary
development machines and CI runners. A stalled coverage preparation retries
once with a single MSBuild node while retaining server reuse.

- For .NET, `bun run coverage` runs the existing full diagnostic with coverlet.MTP.
  `bun run coverage:incremental` can reuse local reports for unchanged inputs.
  The optional diagnostic still compares the recorded assembly baselines and
  can exit nonzero on a difference. Inspect `.artifacts/coverage/summary.json`.
  Never use that exit code as a publication check or automatically edit baselines.
- For shared web components, use `bun test --coverage src/packages/ui` if a
  report would help. The regular `ui:test` target runs the tests without it.

Compare equivalent scopes and inspect untested behavior. A report never
substitutes for an executed test or the acceptance checks in [CI](../delivery/ci.md).
