# Design

## Context

The existing maintenance PR to `main` contains the NuGet pin and native generated locks. Both the Bun audit and affected-image CI jobs perform locked .NET restore before their decisive steps. The vulnerable current `main` therefore cannot be used to queue two independent prerequisite landings. The existing NuGet-patched candidate reached both failing gates.

## Decisions

- Use the existing PR #45 into `main` as the first landing if separately authorized. Preserve its NuGet delta; prepare the Bun override/lock and image inputs independently from the verified NuGet-patched head. One integration publisher adds the two reviewed scoped commits to the existing PR and proves the combined head. No implementation or diagnostic build before approval; without authorization, leave the PR unchanged and unmerged.
- Keep the NuGet pin at 10.0.16 and the Bun override at 11.0.10. Retain the single verified stale architecture-lock edge removal emitted by native generation; leave the standalone fixture lock at base bytes. Do not edit generated lock JSON manually. Keep audit, analyzer, branch protection, and CI policy unchanged.
- Diagnose the actual image findings on the NuGet-patched source with the uncached identity image target and CI's Trivy version. Select an immutable, compatible vendor base or an update to the existing verified library substitution only after evidence identifies the cause. Preserve realm, authorization, tenant scope, theme, optimized runtime and image wiring. If the approved toolchain, package/DB access, compatible artifact, or diagnostic target is missing, stop without guessing or weakening a gate.
- Both the framework restore and the two security gates must pass on the composed candidate. Image build includes the Bun inputs; isolated image diagnostics do not replace the composed scan. Source fingerprint, Docker image ID, pinned base reference, complete OS/library reports and exact candidate identity are part of the proof. A skipped gate or incomplete report is not evidence.
- Codegen profiles exist only at the pinned commerce source, not on inspected `main`. Independently retrieve and verify the checksum-bound overlay and four forced locked-restore logs through authorized storage before accepting commerce proof. Do not publish the overlay or modify PR #42. Carry only the NuGet delta downstream through its separately approved native restore/lock path, not the combined landing commit.

## Verification plan

| Scope | Surface and exact input | Owner and timing | Evidence |
| --- | --- | --- | --- |
| NuGet native locks and restores | .NET 10.0.401, public feed/audit access; exact maintenance candidate, and commerce base `593f83e46884d1ab74f12f1f87c8c9cb0f9a0f51` plus verified overlay | NuGet publisher before review; independent reviewer checks retrievable proof | Eight normal plus one static main rows, matching fixture comparator, audited forced locked restores; normal/static/both codegen logs and 25 patched rows in verified bundle |
| Bun audit and graph | `bun install --frozen-lockfile` and existing `bun run security:audit` on the NuGet-patched composed candidate; pinned repository Node/Bun | Bun owner before publication; final PR job before merge | 11.0.10 resolved throughout affected graph, job and actual audit step pass, matching report or log/graph |
| Keycloak candidate | `bun run nx run keycloak-theme:container:build` with Docker and verified inputs; Trivy 0.76.2 local-only OS/library scan, DB and toolchain access; final affected-image job | Image owner diagnoses at `0bedfb5dd6f260a59b6ec466e124879e3662a37b` or verified replacement; publisher repeats composed proof; reviewer checks final CI | Candidate fingerprint equals Docker image label, reports bind to same ID and contain both populated target classes; fixable gate passes locally and is not skipped on final PR event |
| Exact-head CI and delivery | PR #45 with final head/base and checked-out SHA recorded independently; MCP Actions reads and authorized merge actor | Independent reviewer and integration owner before guarded merge | Both aggregates, dependency review, policy step and identity lanes pass; guarded merge, landed SHA and approved downstream route read back |

## Recovery

Mismatched or inaccessible evidence leaves its gate open. On regression, stop downstream adoption and use a reviewed corrected patch rather than reverting to a vulnerable dependency or bypassing audit. No rollout, data migration, or spec-level change is part of this proposal.
