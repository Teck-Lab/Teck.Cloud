## Why

Independent CI jobs rebuild the same theme and rely on Maven availability.

## What Changes

- Build once or pull a verified matching image and run existing test consumers.
- Publish the tested main image to GHCR after CI and security pass. Check provenance on reuse.

## Impact

Teck.Cloud build and developer tooling. No service API or deployment changes.
