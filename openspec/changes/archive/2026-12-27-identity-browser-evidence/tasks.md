- [x] Consolidate the duplicate startup and exercise every existing assertion.
- [x] Verify logout at the real browser boundary and retain safe diagnostics.

The Application E2E job passed on [PR #62](https://github.com/Teck-Lab/Teck.Cloud/pull/62).
The protected path test checks signed-out UI, cookie removal and the next
login prompt. It preserves masked browser diagnostics on failure.
