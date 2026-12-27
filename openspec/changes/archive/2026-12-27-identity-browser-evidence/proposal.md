## Why

Both identity tests boot a full stack and repeat the same ordinary-user journey. A logout timeout leaves no redirect evidence.

## What Changes

Exercise the shared state once, keep separate browser sessions, and capture safe logout diagnostics. This changes test execution only.
