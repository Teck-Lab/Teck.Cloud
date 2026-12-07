## Context

The existing affected container lane builds Keycloak locally and scans it with Trivy 0.76.2. The historical failed job did not retain artifacts. A failure log alone cannot prove both report shape and complete finding coverage. No candidate image is published to a registry.

## Decisions

1. Evidence-only phase: retain the native blocking scan and add explicit absolute-path raw full/fixable JSON outputs, Docker image/build and runner provenance, and narrowly scoped artifact upload even on native failure. The evidence run must be reviewed independently before activation; no clean fallback for missing artifacts or mismatched identities.
2. Activation phase: compare the full report's expected fixable multiset with the actual fixable report in both directions. Use status plus fixed version with the pinned scanner's serialization; reject unknown, malformed or contradictory states. An exact reviewed match may be accepted once, not deleted or hidden. Additional, duplicate, or expired eligible findings still block. Keep all other scanner behavior and security lanes enforced.
3. Bind reports to the runner's local Docker image ID, source fingerprint, selected local tag and exact base. The runner must not pull a replacement local-tag image. Keep SHA, run and attempt provenance separate from raw report bytes.
4. No state migration. Rolling back activation restores native blocking with evidence retained. Before expiry or when a compatible upstream image is proven, remove the exception under normal review. No automatic renewal, deployment, package patch, or broad suppression.

## Verification plan

| Requirement | Check and target | Prerequisites / access | Expected evidence and timing |
| --- | --- | --- | --- |
| Establish scanner evidence | Existing `Affected container builds` on the evidence-only PR head and its actual tested merge tree | Hosted Ubuntu runner, same-job Docker/Nx build, pinned Trivy and DB; artifact download by an independent authorized reviewer | Native step still fails for affected image; complete paired reports and recorded image/checkout/run provenance independently match before activation |
| Verify completeness | Node fixture tests at the activation commit: `node --test tools/check-keycloak-image-vulnerabilities.test.mjs` | Pinned Node; synthetic, deterministic fixtures matching confirmed wire schema | Omitted unrelated fixable HIGH and CRITICAL findings fail, as do missing reports/identity or unknown status; actual matching empty reports pass |
| Bound acceptance | Local fixtures, then the existing hosted image job at the current tested merge candidate | Pinned tools, exact branch pair, Docker, artifact access and unaffected GitHub checks | Only three exact allowed rows accepted; cutoff and extra finding fail; report bytes unchanged and visible; current decision uploaded before delivery |
