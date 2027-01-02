## Context

The Commerce AppHost binds temporary loopback endpoints. Multica expands only the allocated port in its single environment link. Browsers cannot reach worker loopback.

## Decisions

Each foreground command holds a connection to a checkout-specific local supervisor. The last disconnect shuts down its isolated AppHost. Each UI has an independent start request and readiness marker. Aspire starts its gateway and migration, waits for gateway health and verifies the sign-in page. Reopening the UI reuses the migrated database. Ordinary Commerce runs still start everything.

The supervisor fixes the staff sign-in mode when it starts the AppHost. Managed WARP previews default to password-only; the declared `admin-mfa` environment opts in explicitly and must start first in that checkout. The supervisor rejects a mismatched Admin attachment rather than silently reusing a run with the other mode. The retired numbered preview slots, their standalone reservation and cleanup, legacy `tecklab.dk` hostnames and front-certificate route are removed with no fallback. The launcher, theme builder and AppHost accept only dynamic 16-hex WARP run and image IDs.

The Multica port identifies a temporary entry link. Its only response is a redirect to a fixed surface of a randomly named run. One private TLS listener routes validated hostnames to worker Unix sockets. Keycloak clients use the same issuer via worker DNS. Keep dashboard credentials on the internal hop. The browser uses the enrolled device's Gateway DNS override and private /32 route. No worker task receives DNS credentials.

## Risks and rollback

The shared worker is a trusted development boundary. The dashboard contains sensitive controls. Stop the new environments and revert the sidebar declaration and launcher together if needed. No numbered-slot or legacy connector fallback is retained.

## Verification plan

On the proposed revision run the Node launcher tests, AppHost unit tests and strict OpenSpec validation. Check the companion OpenTofu mock plans and Compose configuration. Before rollout, verify an unknown hostname returns 404 over WARP, public DNS has no address and an unauthorized enrolled device is denied. On a disposable worker checkout test each UI alone and both together, check real sign-in, opt-in MFA, copy/paste and hot reload, then close one UI and finally the last environment. Verify numbered preview IDs and legacy hostnames are rejected, another checkout stays available and stale run hosts fail. Keep screenshots free of secrets.
