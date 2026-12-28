## Why

Commerce needs a way to exercise Stripe Checkout and signed events without changing the fast simulator or sharing development data with CI.

## What Changes

Add an explicit sandbox option to the Commerce AppHost and a manual CI sandbox check. Keep Orders, its authorization, its webhook contract and production settings intact.

## Impact

Teck.AiTools supplies the CLI and Stripe skills. Teck.Coolify keeps the development credential in the worker's private proxy. CI uses its own Stripe sandbox.

Provision missing catalog entries automatically for both sandbox runs. Retain the current simulator default, manual CI trigger and production boundaries.
