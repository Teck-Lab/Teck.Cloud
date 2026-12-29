## 1. Replace custom checks

- [x] 1.1 Use native CLI comparisons and validation with the Bun entry points.
- [x] 1.2 Move business and compiled contract tests into affected transport projects.

## 2. Verify

- [x] 2.1 Update references, prove rejection paths and run verification.

## Verification notes

- The original main revision could not be loaded by oasdiff. Deliver the missing PostgreSQL example definitions first. All 13 Nx tasks passed against the corrected Git tree without a custom Git adapter or an exception for the old document.
- Replaced tests of verifier diagnostics with 44 transport tests and checked both comparison CLIs on removed endpoints, changed field numbers, invalid history and the empty first tree. The 176 repository tooling tests passed.
- The HTTP and event tests cover fixture agreement, caller scope, payment and activation, projection history, license claims, topology and recovery. The gRPC suite builds and reads the real .NET descriptors. The provider and consumer sign-off process is unchanged.
