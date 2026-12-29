## Context

The Commerce AppHost binds temporary loopback endpoints. Multica expands only the allocated port in its single environment link. Browsers cannot reach worker loopback.

## Decisions

Use one foreground environment, a private Caddy entry point and two independently reserved host groups. Each group is owned for the lifetime of the launch. Fixed first-level names avoid wildcard DNS, zone credentials in tasks and subpath rewrites. Route only the declared browser origins, with private backchannels for identity. Keep the existing commerce profile, validation and service graph. Development staff password-only mode remains loopback-only.

## Risks and rollback

Cloudflare must validate Access before forwarding. Treat preview operators as trusted developers because the dashboard contains sensitive controls. Scope to the remote worker. Stop environments and disable the connector before removing routes.

## Verification plan

Check both dashboard slots, their application links, staff MFA and independent cleanup. Verify signed-out visitors and nonmembers cannot reach any preview. Confirm the issue's Deliverables show the verified UI without secrets.
