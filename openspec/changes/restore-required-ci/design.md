## Approach

Keep full-history scanning and exact historical exceptions. Replace the same-host retry with one Google Central mirror attempt on HTTP 429. Use separate Maven repositories, strict checksums and the pinned Guava hash. Revert the resolver and Dockerfile together to roll back. The separate image scan decision belongs to #52.

## Verification plan

- On the PR and landed main revision, check the existing Dependencies and secrets job for a clean full-history scan. In a disposable Git repository, commit then delete a synthetic marker and confirm the same scanner still rejects the history.
- Reproduce throttling locally by substituting the Maven invocation in a temporary copy with a command that emits the primary transfer error and exits nonzero. Confirm a second call uses the mirror. With a 403 or checksum error expect one failed call. Never ship a test endpoint.
- Check the real identity build and nonempty full KIND test summary in Actions on the same revision. A skipped target is insufficient. Verify both required checks in GitHub before delivery.
