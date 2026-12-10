# Tasks

## 1. Review the exact planning revision

- [ ] 1.1 Publish only the validated planning files on the existing working branch. Verify the published SHA and rerun `openspec validate harden-audited-build-dependencies --strict` against its exact config and change bytes before independent Plan Review.
- [ ] 1.2 Obtain independent review and explicit project-lead authorization of the combined scope for the same plan revision. Until then, no diagnostic build, implementation, or merge.

## 2. Verify and prepare the scoped deltas

- [ ] 2.1 Preserve the existing NuGet metadata and generated locks. Run native normal/static locked proof on the exact candidate and verify the scoped architecture-lock comparator and standalone fixture baseline bytes.
- [ ] 2.2 Verify the independently retrievable commerce overlay against its pinned base and expected hash. Review the normal, static, Licensing codegen, and Orders codegen forced locked logs and package inventory.
- [ ] 2.3 In the tooling slice, pin the Bun override and regenerate the frozen lock. Verify the resolved minimatch version and run `bun run security:audit` on the NuGet-patched candidate.
- [ ] 2.4 In the isolated image slice, capture fixable findings from the uncached local candidate using the CI-pinned Trivy. Match source fingerprint, Docker image ID, report ID binding, and populated OS/library package targets. Change only eligible pinned image inputs; stop if this cannot preserve the identity runtime contract.

## 3. Prove and deliver the composition

- [ ] 3.1 Compose the two scoped remediation commits with the NuGet delta; repeat the full local image proof on the composition. Verify this same final PR head/base in both CI aggregate gates, including the actual Bun audit, non-skipped Keycloak gate, .NET policy and dependency review.
- [ ] 3.2 With exact-head independent review, qualifying CI, and repository protections confirmed, perform the guarded merge. Record the landed SHA, closure and approved NuGet-only downstream route. Do not write to the commerce PR.
