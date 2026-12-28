## 1. Workspace tooling

- [x] 1.1 Pin local tools and run all five protocol projects through Bun and Nx.
- [x] 1.2 Verify invalid examples, breaking edits, baseline handling and affected isolation.

## 2. Delivery

- [x] 2.1 Wire the shared command into CI and document the commands and limits.
- [x] 2.2 Verify regression tests, workflow checks and OpenSpec.

## Verification notes

- Verified all five projects, both generated clients, Protobuf compilation and domain checks. The Node suite covers Git baselines and transport selection. Invalid HTTP, Commerce and SignalR example mutations failed validation.
- Redocly exposed two missing example components. Restored them from draft fixtures. For the single broken historical Git blob, supply empty example objects on stdin so oasdiff can compare the actual wire schemas. A small Bun helper reads local Git objects for both protocols without copying repository history or assuming a particular checkout layout.
- Scoped Buf style exceptions to existing service files. Kept FILE compatibility checks. Pinned the audited fast-json-patch resolution used by Ajv CLI. Actionlint, offline Zizmor and Bun audit passed.
