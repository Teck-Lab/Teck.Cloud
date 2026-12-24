# Repository tooling

Read [CI](../docs/delivery/ci.md) for workflow contracts, [coverage](../docs/testing/coverage.md)
for coverage tools and [quality](../docs/development/dotnet-quality.md) for .NET policy validation.

- Prefer native Nx/language tooling over another build system. Keep commands
  compatible with Windows development and Linux CI; handle paths/quoting explicitly.
- Treat external inputs as data. Do not leak credentials or invoke a shell with
  untrusted interpolated text. Use bounded operations and meaningful failure codes.
- Coverage reporting is optional. Keep real test failures blocking and never
  substitute a cached report for required test execution.
- Security tooling fails on actual findings and operational errors; an unavailable
  scanner is not a clean result.
- Test behavioral changes, including rejection/error paths, with node:test in
  tools/*.test.mjs. Run bun run test:tooling and the relevant real command.
- Keep generated reports under .artifacts and out of source. Align workflow calls
  and documentation when interfaces change.
