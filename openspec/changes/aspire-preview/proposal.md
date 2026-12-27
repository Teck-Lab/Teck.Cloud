## Why

Reviewers need direct web access to the Commerce stack on the remote worker without streaming a desktop or publishing internal services.

## What Changes

- Give each checkout one expiring Multica environment with an authenticated Aspire dashboard.
- Use isolated temporary infrastructure and two pre-provisioned sets of private preview routes.
- Keep local development and existing deployment contracts unchanged.
- Offer a Steel browser for each active Commerce preview on the same trusted worker.
  Keep the dashboard-only option and the existing GitHub organization policy
  for all preview hosts through Cloudflare Access. No production data changes are required.

## Capabilities

### New Capabilities

- `aspire-preview` covers launch, authentication, browser navigation and independent cleanup.

## Impact

Teck.Cloud owns the AppHost and environment. Teck.AiTools supplies Caddy, Teck.Coolify supplies the private ingress and Teck.Terraform supplies exact DNS records and Cloudflare Access. No production data migration.

## Three-tab review (TECCL-68)

Open Storefront, Admin and the Aspire dashboard in one slot. Let reviewers choose whether to follow the automation tab and reduce visible pointer lag. Teck.Cloud owns the launcher and the protected viewer response. Keep the existing worker, tunnel, access policy and browser budget.
