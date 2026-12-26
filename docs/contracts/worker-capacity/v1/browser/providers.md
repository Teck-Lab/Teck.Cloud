# Browser provider decisions for v1

**Evidence as of 2026-12-17.** Official documentation was reviewed via web-search
results only. Sandbox network policy blocked direct page reads (HTTP 403 /
`ERR_CERT_AUTHORITY_INVALID`). The links below identify those indexed results,
not successfully fetched pages. The Kernel API mirror is identified separately.
No runtime tests, account checks, vendor calls or funded activation are implied.

- **VERIFIED VIA OFFICIAL SEARCH RESULT** means only that the indexed result
  reported the claim. This is the evidence level for the vendor facts below,
  not confirmation of current prices, configuration, guarantees or entitlements.
- **UNKNOWN** means not established by that material, not necessarily absent.
  Before integration, directly verify all required controls, units and plan
  limits, including unknowns. Unverified or unsupported required controls make
  the candidate ineligible. Do not infer one vendor's behavior from another.
- **BLOCKED AT KICKOFF** means no activation. Paid allowance is zero:
  `budget_denied` for any paid option before provider contact. Free tiers and
  included credits are neither verified capacity nor permission to call.
  This contract authorizes no purchases, calls or deployment.

## Decision table

| Provider ID              | Connect / server auth      | Isolation risk              | Lifetime / timeout                 | Concurrent / plan                     | Network                                                | Billing / hard cap                           | Inspect, stop and reconciliation                               | Live/debug risk           | Kickoff                                |
| ------------------------ | -------------------------- | --------------------------- | ---------------------------------- | ------------------------------------- | ------------------------------------------------------ | -------------------------------------------- | -------------------------------------------------------------- | ------------------------- | -------------------------------------- |
| `cloudflare-browser-run` | CDP / bearer               | Defaults UNKNOWN            | Idle 60 s; keep-alive up to 20 min | Free 3, paid 200                      | UNKNOWN                                                | Browser-hours + concurrency; API cap UNKNOWN | List/delete; closing is not proof; reconciliation UNKNOWN      | DevTools control URL      | BLOCKED AT KICKOFF                     |
| `browserbase`            | CDP / API key              | Context preserves login     | 60 s to 6 h                        | Free/Developer/Startup 3/25/100       | Proxy; private controls UNKNOWN                        | Hours + proxy; API cap UNKNOWN               | Create status; termination/reconciliation UNKNOWN              | Live View control URL     | BLOCKED AT KICKOFF                     |
| `kernel`                 | CDP / auth UNKNOWN         | Persistent profiles         | 10 s to 72 h reported              | Free/Hobbyist/Start-Up 5/10/150       | Proxy; enforcement UNKNOWN                             | GB-second; API cap UNKNOWN                   | Reconnect/delete; reconciliation UNKNOWN                       | Live view URL             | BLOCKED AT KICKOFF                     |
| `browserless`            | CDP / URL token            | Persistent state            | Plan 2/15/30/60 min                | Monthly 2/5/30/80; yearly 2/10/40/100 | Some proxies; private controls UNKNOWN                 | Time units + extras; API cap UNKNOWN         | Dashboard/stop URL; reconciliation UNKNOWN                     | Live URL                  | BLOCKED AT KICKOFF                     |
| `local-chromium`         | Loopback CDP / broker only | Fresh non-default directory | Broker deadline                    | Operator slot                         | Isolated single approved dev origin for private access | Zero vendor spend; operator limits           | Supervise process, close and confirm; ambiguous launch UNKNOWN | Privileged local endpoint | Contract candidate only; not activated |

## Required broker controls

Apply the [broker lifecycle and isolation rules](README.md) to every row. Keep
credentials, upstream endpoints and vendor session IDs server-side. Never send
provider secrets, live/debug links or raw exceptions to tasks, panels or logs.
The broker gateway must mediate CDP rather than forward it transparently:
allowlist the task CDP surface, deny provider CDP extensions such as live-URL
calls, deny upstream control/debug URL results, and confine each browser
process to a task sandbox with no broker host secrets, configuration or other
tenants' files readable. A fresh profile is not filesystem isolation. Require
broker-controlled egress and downloads, one short-lived gateway grant at a time
and broker-clamped expiry; deliver grant secrets only to the task-isolated
helper over its direct authenticated channel, never through Multica hook or
MCP tool-result text. Cloud providers must never have a route to private
development servers. Every metered or paid provider remains ineligible for v1;
only zero-vendor-spend local Chromium can be considered, so v1 has no metered
attempt with unresolved billing. A future major version that admits a metered
provider must first model confirmed non-allocation with unsettled billing as a
retained stop state rather than freeing its reservation. No provider-side
uniform hard cap, idempotent allocation or unreliable-outcome recovery was
established. Reserve maximum spend, duration and a unique task slot before
contact. Reconcile uncertain creates and
closes by stable operation, provider ID/listing where supported or local
supervision. Hold budget and slot on uncertainty; no fallback after an unknown
outcome. Only sequential, proven unallocated, policy-equivalent candidates with
a new reservation check qualify.

## Cloudflare Browser Run

- [CDP session management](https://developers.cloudflare.com/browser-run/cdp/session-management/)
  reports `webSocketDebuggerUrl`, HTTP session listing and target URLs. The
  Chrome DevTools frontend link reportedly expires after five minutes. Treat it
  as control-capable. Engine/version, CDP URL expiry/reuse, frontend authority
  beyond normal authorization, default ephemeral isolation, context reuse and
  persistence controls are UNKNOWN. HTTP delete reports `status: closing` on
  success; idempotency and uncertain create/close reconciliation are UNKNOWN.
- [Get started](https://developers.cloudflare.com/browser-run/get-started/):
  REST uses a bearer API token with `Browser Rendering - Edit` permission.
  Proxy, URL allow/deny, egress region, private-IP/localhost access and file
  transfer restrictions are UNKNOWN.
- [Limits](https://developers.cloudflare.com/browser-run/limits/): idle close
  defaults to 60 seconds; `keep_alive` reportedly allows up to 20 minutes idle.
  Fixed active maximum UNKNOWN. Rollouts can end sessions; disconnect need not
  close one. Free: 3 concurrent, one start per 20 seconds, 10 browser minutes
  per day. Paid: 200 concurrent, 3 starts per second; higher limits by request.
- [Pricing](https://developers.cloudflare.com/browser-run/pricing/): Workers Paid
  includes 10 hours/month then $0.09/browser-hour. Separately, $2 per additional
  browser above 10 monthly-average concurrent browsers; that billing threshold
  is not the operational 200-session cap. Hard spend cap API UNKNOWN.

## Browserbase

- [Create a session](https://docs.browserbase.com/reference/api/create-a-session):
  `X-BB-API-Key` authenticates calls. Creation returns `connectUrl`, session ID,
  status and expiry for Playwright/CDP access. Engine/version, separate URL
  expiry/reuse, list and terminate APIs, idempotency and reconciliation are
  UNKNOWN. `timeout` defaults to project `defaultTimeout` and accepts 60 seconds
  to 6 hours. `keepAlive` survives disconnect, not the session timeout.
- [Context persistence](https://www.browserbase.com/blog/keep-browser-sessions-logged-in)
  can preserve cookies and logins across sessions; require a fresh context.
  [Live View](https://docs.browserbase.com/platform/browser/observability/session-live-view)
  exposes `debuggerFullscreenUrl` for viewing/control; treat it as bearer-like.
- [Proxies](https://docs.browserbase.com/platform/identity/proxies): managed
  `proxies: true` or custom proxy; managed residential service is US best effort
  and traffic can cost extra. URL rules, private-network/localhost access and
  upload/download restrictions are UNKNOWN.
- [Pricing](https://www.browserbase.com/pricing): Free 3 concurrent, 1 browser-hour;
  Developer 25, $20/month including 100 hours then $0.12/hour; Startup 100,
  $99/month including 500 hours then $0.10/hour. Separate proxy allowance and
  overage. An older documentation example reportedly differs; verify actual
  project limits. Start rate and hard spend cap API UNKNOWN.

## Kernel

- [Browsers](https://dev.kernel.sh/browsers): creation returns `cdp_ws_url` for
  Playwright/CDP. Protect `browser_live_view_url` as sensitive live access.
  Delete and reconnect by session ID are described. Engine/version, URL
  expiry/reuse, exact key/header scheme, inspect/terminate authentication,
  idempotency and reliable uncertain create/delete reconciliation are UNKNOWN.
- [Persistence](https://dev.kernel.sh/ai-library/browser-session-persistence-for-ai-agents)
  includes persistent profiles and session reconnect. Use a new profile.
  Proxy and network configuration are mentioned; exact allow/deny enforcement,
  private-IP/localhost access, egress regions and file rules are UNKNOWN.
- [POST /browsers](https://skmtc.dev/kernel/apis/kernel-api/docs/browsers/post)
  was returned on `skmtc.dev`, **not** the primary Kernel docs host. Treat its
  claims as provisional: `timeout_seconds` default 60 seconds, configurable
  10 seconds to 72 hours; inactivity polling every five seconds may shift
  termination by roughly five seconds either way. Standby and reconnect are
  described. Confirm directly before relying on any timing.
- [Pricing](https://www.kernel.sh/pricing): $0.0000166667/GB-second; Free 5
  concurrent and $5 listed, Hobbyist 10 at $30/month with $10 credit, Start-Up
  150 at $200/month with $50 credit, Enterprise custom. Idle time and proxies
  reportedly not charged. Creation rate and hard spend cap API UNKNOWN.

## Browserless

- [Create a session](https://docs.browserless.io/overview/getting-started/create-a-browser-session):
  Puppeteer/Playwright connect via WebSocket/CDP. Engine/version and URL
  expiry/reuse UNKNOWN. [API keys](https://docs.browserless.io/overview/api-keys):
  BaaS commonly embeds an API token in the URL query. Keys are revocable in
  the dashboard. Never log upstream URLs or pass them to clients.
- [Persistent state](https://docs.browserless.io/baas/session-management/persisting-state)
  can retain cookies; require isolated state. External proxies exist in some
  configurations. URL restrictions, egress region guarantees, private-IP or
  localhost access and file restrictions are UNKNOWN.
- [BaaS](https://docs.browserless.io/baas/start) and
  [timeouts](https://docs.browserless.io/enterprise/private-deployment/timeouts):
  Free, Prototyping, Starter and Scale respectively report 2, 15, 30 and 60
  minutes per session. Hosted default and idle timeouts UNKNOWN. In that same
  plan order monthly concurrency is 2, 5, 30, 80; yearly 2, 10, 40, 100.
  [Best practices](https://docs.browserless.io/baas/best-practices) note possible
  429 at capacity.
- [Unit consumption](https://docs.browserless.io/overview/unit-consumption):
  browser time in 30-second increments, proxy traffic and CAPTCHA solves.
  Plans include allowances; paid overage possible unless spend limits cap it.
  Hard cap configuration by API UNKNOWN.
- [Dashboard](https://docs.browserless.io/overview/dashboard) lists active
  browsers and supports termination. The session API returns a stop URL taking
  DELETE to end the session and delete stored data. Idempotency and uncertain
  create/close reconciliation UNKNOWN. [CDP extensions](https://docs.browserless.io/api-reference/cdp-extensions):
  `Browserless.liveURL` provides sensitive live access for up to five concurrent
  viewers. Link timeout controls the link, not browser lifetime, and cannot
  exceed the browser's remaining lifetime.

## Local Chromium and private development servers

[Playwright BrowserType](https://playwright.dev/docs/api/class-browsertype)
can launch Chromium or use `chromium.connectOverCDP()` with an existing local
DevTools endpoint. CDP is Chromium-only and lower fidelity than Playwright's own
protocol. No vendor account token is needed. A reachable debugging port grants
powerful control. [Chrome's remote-debugging change](https://developer.chrome.com/blog/remote-debugging-port)
requires a non-default user data directory for remote-debugging flags from
Chrome 136.

The broker must launch its own browser and fresh directory/context, bind CDP
only to loopback inside the isolated fixture and expose only the authenticated
gateway. Never attach to user tabs, reuse a profile or publish a relay. A local
browser may reach services visible to its host. Project-specific controls are
UNKNOWN from vendor material; enforce outside the browser, allowing only the
single task-approved private development origin in private mode. The operator
owns lifecycle, isolation, limits, billing and explicit browser/context closure.
No provider-level caps are implied (UNKNOWN); no vendor session-list/stop API
or debug URL expiry applies. Confirm process cleanup and profile disposal;
reconciliation beyond local supervision for an ambiguous launch is UNKNOWN.
