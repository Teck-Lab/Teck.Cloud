## Why

Review the Commerce integration branch before merge from the worker running the task, with no infrastructure provisioning by agents.

## Scope and proof

- Provide independent sample Storefront and Admin views, a searchable API contract viewer, and the complete disposable Commerce stack. Test generated Multica declarations, rendering, isolated expiry and denied routes.
- Reuse Commerce.Lifecycle and its existing identity, gateway, order, licensing and payment boundaries. Verify the public redirects with a browser and exercise gateway readiness. Interactive review never counts as automated E2E evidence.
- Teck.Terraform owns optional per-worker DNS and Access setup. The Windows connector passes only approved HTTP traffic to dedicated worker sockets. No public backend, management API, test control endpoint, browser credential or service token.
- Roll back by stopping the preview and opting out of the extra worker routes. The existing login preview and default E2E lifecycle remain independent.
