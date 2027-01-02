# Proposal

## Why

Teck.Cloud #203 tracks a main CI failure before the dedicated PostgreSQL HTTP compatibility comparison can run. The last successful CI baseline contains two unresolved example references; #172 repaired the examples in the candidate but not in the historical document CI reads.

## What Changes

- Restore the existing oasdiff comparison against the same effective Git baseline, including all intervening contract changes.
- Demonstrate a comparison against the actual PR target and the effective main-push baseline without weakening compatibility failures. Separately record the normal green main push run after landing.

## Capabilities

No spec delta: this repairs a repository-tooling check. The HTTP API, published document and compatibility policy are unchanged.

## Impact

Teck.Cloud contract verification and its existing regression suite only. No product code, generated client, database migration, deployment, or dependency on the managed PostgreSQL work in #201 or plan-only PR #202.
