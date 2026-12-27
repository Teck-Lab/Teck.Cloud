## Context

The Commerce AppHost binds temporary loopback endpoints. Multica expands only the allocated port in its single environment link. Browsers cannot reach worker loopback.

## Decisions

Use one foreground environment, a private Caddy entry point and two independently reserved host groups. Each group is owned for the lifetime of the launch. Fixed first-level names avoid wildcard DNS, zone credentials in tasks and subpath rewrites. Route only the declared browser origins, with private backchannels for identity. Keep the existing commerce profile, validation and service graph. Development staff password-only mode remains loopback-only.

## Risks and rollback

Cloudflare must validate Access before forwarding. Treat preview operators as trusted developers because the dashboard contains sensitive controls. Scope to the remote worker. Stop environments and disable the connector before removing routes. Existing local and Steel flows are independent.

## Verification plan

### Shared worker browser

The Multica declaration selects either the existing dashboard or a browser with
the same Commerce lifecycle. The two checkouts share a trusted network namespace.
Separate disposable Steel containers prevent accidental profile and tab sharing.
They do not isolate hostile code. Reserve the existing slot before starting
anything and use distinct loopback ports for the API and Chrome debugging.
The agent attaches explicitly from its checkout. Leave the default worker browser
alone. Teck.Coolify supplies the pinned viewer build and filters the entry host.
Teck.Terraform uses the shared GitHub organization policy for all five Access applications. Teck.AiTools
documents task-local controls. Roll back by stopping the Steel environment and
selecting Aspire Dashboard. Keep the restricted Access policy in place.

- Run the candidate tools tests for the two slots, session-specific viewer and
  cast URLs, untrusted requests, startup and cleanup. Build the AppHost and test
  certificate coverage. Validate the candidate Caddy configurations and Compose
  model. Run OpenTofu mock tests for the shared GitHub organization policy.
- Locally exercise the pinned Steel container with a disposable page and CDP.
  After deployment verify access for a second member, signed-out and nonmember denial, live frames,
  input, navigation, sign-in, hot reload, two concurrent issue checkouts, and
  stop/expiry including stale viewer and socket links on the full Linux worker.
  Record the deployed revisions and results on the delivery issue.

- On the candidate checkout run Node tooling tests for exact names, allocation, capacity, release and invalid inputs. Build the AppHost using the locked SDK and check generated routes with Caddy. Exercise the local worker boundary with disposable listeners.
- Check mock OpenTofu plans, Compose configuration and worker packaging on the matching repository branches. Required PR and merge queue checks in docs/delivery/ci.md apply to each head.
- After deployment use two disposable task checkouts. Verify anonymous denial, one-click dashboard access, both tiers, staff MFA, Scalar and test payment navigation. Stop one, verify stale access fails while the other works, then expire the other. Only the deployed endpoints can prove the external identity and tunnel flow.

## Three-tab review

Use the existing agent-browser session for all three tabs. Discover its tab IDs at launch, restore Storefront and pass only Chrome target IDs to the protected viewer. Keep follow opt-in per viewer. Publish only a validated target ID after wrapper commands. Use the existing per-session GET with a query for that ID, with no new public route. Keep Steel's active-tab binary stream and coalesce pointer updates per animation frame.

Test command order and invalid targets in Node, exercise the pinned viewer with a disposable browser and compare continuous pointer delivery. Verify deployed routing and the browser UI independently. Preserve the existing resource limits absent evidence of sustained contention.

The pinned viewer uses a tab bar and a separate binary stream for the selected tab. Adapt its returned HTML only after validating the session. A changed template must fail the compatibility check rather than silently serve broken controls. When upgrading Steel, exercise the viewer with three tabs, switch six times rapidly and check that one stream remains and frames keep arriving. Replay a continuous mouse movement at 8 ms intervals and check for intermediate motion messages. Check that a manual selection cancels follow and a stale viewer cannot read the focus target.
