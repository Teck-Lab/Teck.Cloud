# Proposal

## Why

Teck.Cloud [#78](https://github.com/Teck-Lab/Teck.Cloud/issues/78) tracks an inherited dependency audit failure. `main`, `integration/teccl-10-commerce`, and the current [Commerce repair PR #77](https://github.com/Teck-Lab/Teck.Cloud/pull/77) share the locked `semver@7.8.5` resolution affected by [GHSA-rfgr-cjwv-66j6](https://github.com/advisories/GHSA-rfgr-cjwv-66j6).

## What Changes

- Deliver an audited frozen dependency graph on `main`: resolve no affected `semver` versions, with the current dependency audit and tooling checks passing on the exact candidate.
- Carry only the landed remediation to `integration/teccl-10-commerce`. Verify that the patch is present on that branch and that required native CI on the current PR #77 merge candidate no longer reports the advisory.
- Keep audit and CI policy, the aligned Nx versions, and the Commerce test repair separate. After the patched base lands, if fresh native #77 CI is missing, use one authorized close/reopen of PR #77 to start both existing workflows. Preserve its reviewed head, base target, patch and other metadata. Do not edit the Commerce code or retarget or merge #77.

## Capabilities

No new or modified product capabilities. The deliverables are the patched locked toolchain and exact-candidate CI evidence.

## Impact

One repository and one standalone issue, with a tooling implementer for the default-branch candidate, Coordination for sync and downstream evidence, and the project lead for merges. Only root `package.json` and `bun.lock` change for the repair. No API, migrations, deployment, or new acceptance fixture.
