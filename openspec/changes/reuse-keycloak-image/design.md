## Design

Use the existing image builder and source label. The images job builds when Nx selects the theme or no verified matching image exists. Transfer the candidate to consumers with one run-scoped archive. Keep the existing local build path. The release workflow can publish the tested archive from a successful main push after both checks pass. Use a digest for consumption and a source fingerprint for discovery. Reverting the workflow restores per-job local builds.

## Verification plan

Check affected selection and rejection of changed inputs locally. On a PR check the image job and native test jobs for successful loads and matching source. On main verify the published digest and GitHub attestation using the repository token. A subsequent unrelated source change should reuse that digest. The publication and reuse checks require a merged change and GHCR access.
