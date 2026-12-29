# Queue resource-intensive tests on a shared worker

## Why

Concurrent agents can start multiple copies of the test infrastructure on one worker.
Waiting for another checkout can consume the deadline for a test before it starts.

## What Changes

Opt into a worker-provided Linux lock for integration coverage and Commerce browser
acceptance. Preserve ordinary developer and CI concurrency, test selection, failure
propagation and execution timeouts. This changes tooling only.

## Capabilities

No product behavior changes. No spec deltas.

## Impact

Coverage and Commerce E2E launchers share a local file lock with the worker's .NET
launcher. No server API, application dependency or GitHub runner configuration changes.
