## Why

Reviewers need direct web access to the Commerce stack on the remote worker without streaming a desktop or publishing internal services.

## What Changes

- Offer separate Backend, Admin and Storefront environments in Multica and matching Bun commands locally.
- Share one backend per checkout and start each gateway with its own UI.
- Give each run a fresh dynamic WARP ID and private HTTPS origins under the development wildcard, with no numbered-slot or legacy connector fallback. Require an enrolled device, GitHub organization membership and the authorized reviewer identity.
- Preserve full local development, opt-in staff MFA in remote review and verified screenshots in Deliverables.

## Capabilities

### New Capabilities

- `aspire-preview` covers launch, authentication, browser navigation and independent cleanup.

## Impact

Teck.Cloud owns the AppHost and environment. Teck.AiTools supplies Caddy, Teck.Coolify supplies the private ingress and Teck.Terraform supplies a private IP route, Gateway DNS and Cloudflare Access. No production data migration.
