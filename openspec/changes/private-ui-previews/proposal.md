## Why

Open the actual in-progress login theme from Multica without exposing identity services, development tools, source directories or customer credentials.

## What changes

- Prepare a checkout-specific Multica environment with a worker-specific HTTPS hostname and a random path. Multica supplies the port, readiness check, stop and four-hour expiry.
- Build the real login theme with Keycloakify sample data in a separate preview entry. Serve compiled assets only. Preserve the production entry, image and identity runtime.
- The worker forwards only live preview sockets. Cloudflare Access must protect each hostname before the tunnel is activated.

## Verification

Run the preview tests and the normal theme checks. Exercise two concurrent environments, close one, verify stale requests fail and render the login controls in Chromium. Separately verify unauthenticated denial and an authorized browser login after Access activation.
