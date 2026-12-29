## Why

Complete the migration from custom contract checkers to supported tooling.

## What Changes

Remove both verifier entry points and the Git adapter. Keep protocol validation and compatibility in the CLIs, and exercise product invariants directly in focused tests.

## Impact

No changes to wire formats or services. Verification ownership moves to per-transport Nx projects.
