## Context

Nx parallelism applies to one invocation. Coverage starts its own test processes,
and the browser fixture starts a deadline before launching Aspire.

## Decisions

The worker supplies one absolute lock path outside every checkout. On Linux, acquire
an exclusive lock before starting a heavy test's deadline. Pass ownership only to
that test's descendants. Release after cleanup or process exit. Bound queue waits,
honor cancellation and fail on lock errors. Unit tests remain independent.

## Verification

Run concurrent Linux processes from different directories against a temporary lock,
including cancellation and failing commands. Verify both Node and Bun. Check the
unconfigured path with the standard tooling tests. Deployment requires a separate
worker image and can be rolled back by removing the opt-in.
