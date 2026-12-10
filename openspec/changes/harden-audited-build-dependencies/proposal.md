# Harden audited build dependencies

## Why

The affected NuGet lock stops audited restores on `main`; the patched candidate reaches two independent Bun and Keycloak image security gates that also fail. Because the latter lanes run the audited restore first, the three narrow fixes must be proven on one merge candidate with every gate intact.

## What Changes

- Restore the .NET package graph with Microsoft.Bcl.Cryptography 10.0.16 and native audited locks. Prove normal and static profiles on the maintenance candidate and commerce-only code generation separately on its pinned source graph.
- Regenerate the frozen Bun lock with the exact minimatch 11.0.10 override for GHSA-3924-r96c-gp9w.
- Remediate only proven fixable findings in the locally built Keycloak candidate through the existing pinned image inputs, preserving realm, authentication, theme, optimized runtime, and deployment contracts.
- Show the three bounded deltas together on the existing maintenance PR to `main`. Preserve existing CI, auditing, warning handling, platform protections, and other PR bases.

## Capabilities

### New Capabilities

None. The NuGet lock refresh, Bun dependency audit repair, and Keycloak image input remediation are non-behavioral deliverables.

### Modified Capabilities

None. A change to an identity or product contract requires separate planning. `skip_specs: true` declares that this change has no behavior deltas.

## Impact

Central .NET package metadata and generated locks; root Bun override and generated lock; digest-pinned Keycloak Dockerfile/runtime descriptor. No schema migration, deployment, or change to public routes or tenant/authorization semantics.
