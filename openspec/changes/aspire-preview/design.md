## Context

The Commerce AppHost binds temporary loopback endpoints. Multica expands only the allocated port in its single environment link. Browsers cannot reach worker loopback.

## Decisions

Use one foreground environment, a private Caddy entry point and two independently reserved host groups. Each group is owned for the lifetime of the launch. Fixed first-level names avoid wildcard DNS, zone credentials in tasks and subpath rewrites. Route only the declared browser origins, with private backchannels for identity. Keep the existing commerce profile, validation and service graph. Development staff password-only mode remains loopback-only.

## Risks and rollback

Cloudflare must validate Access before forwarding. Treat preview operators as trusted developers because the dashboard contains sensitive controls. Scope to the remote worker. Stop environments and disable the connector before removing routes. Existing local and Steel flows are independent.

## Verification plan

- On the candidate checkout run Node tooling tests for exact names, allocation, capacity, release and invalid inputs. Build the AppHost using the locked SDK and check generated routes with Caddy. Exercise the local worker boundary with disposable listeners.
- Check mock OpenTofu plans, Compose configuration and worker packaging on the matching repository branches. Required PR and merge queue checks in docs/delivery/ci.md apply to each head.
- After deployment use two disposable task checkouts. Verify anonymous denial, one-click dashboard access, both tiers, staff MFA, Scalar and test payment navigation. Stop one, verify stale access fails while the other works, then expire the other. Only the deployed endpoints can prove the external identity and tunnel flow.
