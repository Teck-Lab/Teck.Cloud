## 1. Restore required CI

> [#58](https://github.com/Teck-Lab/Teck.Cloud/pull/58) landed. The original
> candidate and KIND evidence is not established by this reconciliation.
> The current scanner selects event-specific ranges in `tools/gitleaks-range.mjs`.
> Do not sync the old full-history requirement as current behavior.

- [x] Correct only the three classified history findings and the invalid ignore header.
- [x] Replace repeated Central retries with bounded fallback and retain integrity checks.
- [ ] Verify the history control, throttling behavior, real image build and full KIND tests on the candidate and check the landed main runs.
