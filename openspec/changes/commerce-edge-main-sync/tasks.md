# Commerce Edge Main Sync Tasks

## 1. Verify and land the independent upstream sync

- [ ] 1.1 Coordination verifies the pinned upstream tree, repository rules, and exclusive writer window. Hopper independently reviews the exact sync candidate. Use S1 to require the three-path manifest and exact-head CI and security evidence before the ancestry-preserving merge.
- [ ] 1.2 Coordination verifies the landed integration parents and tree against S1. Record the landed SHA and run links; stop on mismatch without rewriting history.

## 2. Renew proof on the existing contract candidate

- [ ] 2.1 Coordination updates PR #34 from its unchanged integration base and proves the original head and the synced base are ancestors of the result. Require S2 manifest equality and keep planning files out of the contract diff.
- [ ] 2.2 Anders runs the published-contract verifier, full tooling tests, and locked protobuf rebuild (A1-A3); Hakon checks the same head read-only. Verify untouched basket success, malformed upstream rejection, and frozen structural pins without treating static checks as runtime proof.
- [ ] 2.3 Hopper reviews the refreshed candidate; Coordination separately verifies S3 on its current checkout before any contract merge. The repository owner classifies and handles the history-scan findings separately; no suppression is part of this change.

## 3. Retain the product delivery evidence

- [ ] 3.1 Anders runs the Stage 2A backend matrix (B1-B5, applicable C1-C5) on the replacement candidate, including durable restart, tenant denials, runtime catalogue trust changes, and cross-instance Redis.
- [ ] 3.2 Hakon runs Stage 2B builds and exact-head Web tests (W1-W6, applicable C2 and C4), including separate sessions, scoped paging, checkout recovery and offline UI behavior.
- [ ] 3.3 Lovelace and Coordination verify Stage 3 and final integration (E1-E4 and C1-C5): confirm the real target and approved artifact-byte readback before release; require same-attempt browser, transport, Redis, and event evidence on the correct trees. Keep delivered contract evidence D1-D3 historical.
