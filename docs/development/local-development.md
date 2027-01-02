# Local Aspire and KIND

Sign into dhi.io before starting containers. The [KIND registry setup](../platform/kind.md#registry-login) covers the separate Helm and node pull configuration.

The AppHost has four profiles. Run it from your IDE or use the Bun
shortcuts below. Bun remains the JavaScript package manager and Nx owns test selection.

| Profile          | Command                               | Purpose                                                                        |
| ---------------- | ------------------------------------- | ------------------------------------------------------------------------------ |
| commerce (HTTPS) | `bun run dev`                         | Storefront, Admin, both gateways, Orders, Licensing and local dependencies     |
| development      | `bun run dev:infra`                   | PostgreSQL, RabbitMQ management, Keycloak and Redis Sentinel                   |
| kind             | `bun run dev:kind`                    | Reusable local Kubernetes cluster through the upstream Aspire KIND integration |
| sentinel         | AppHost argument `--Profile=sentinel` | Focused Sentinel failover testing                                              |

## Development prerequisites

Install the repository-pinned .NET SDK, Node and Bun, then restore with
`bun install --frozen-lockfile` and `dotnet restore Teck.Cloud.slnx`. Run a supported
container engine. Aspire supports Docker and Podman; choose the engine using
`ASPIRE_CONTAINER_RUNTIME`. A remote engine must have a working connection before
starting Aspire. On WSL2/Podman, repair the machine's connection if its configured
SSH endpoint is unavailable; this repository does not hard-code a machine IP or
silently start a different engine.

Configure the standard Aspire parameter `Parameters:redis-advertised-host` once
through AppHost user secrets/configuration. It must be reachable from both host
processes and containers. See [Sentinel networking](../platform/redis-sentinel.md). Tests use
`TECK_REDIS_ADVERTISED_HOST` for the same address. CI uses its Docker bridge address.
Do not use loopback for Sentinel when containers and clients are on different hosts.

For a Windows Podman machine using WSL2 with a routable eth0 address, this
PowerShell example selects the machine IP for the current terminal only.
Run it again if the machine address changes.

```powershell
$env:ASPIRE_CONTAINER_RUNTIME = 'podman'
$interface = podman machine ssh ip -4 -o addr show dev eth0 scope global
if ($interface -notmatch 'inet ([0-9.]+)/') { throw 'No IPv4 address on eth0' }
[Environment]::SetEnvironmentVariable('Parameters__redis-advertised-host', $Matches[1])
bun run dev
```

If both services report an unhealthy Redis dependency, check the Sentinel
logs for `+sdown`. Test the advertised address and published primary port
from Windows with `Test-NetConnection` and from a sibling container. A
successful localhost connection alone does not establish that route.

The normal HTTPS launch profile opens the authenticated Aspire dashboard. Aspire
generates dependency credentials; never commit them. The dashboard exposes endpoints,
logs and resource state. Resources are session-owned and disposable, with no persistent
application database volume in this initial setup. Stopping the AppHost removes its
containers and local test data. This is deliberately a development/test foundation.

## Early startup diagnostics

Before resources start, run mode checks the selected engine's API with a bounded,
noninteractive probe. Commerce, Development and Sentinel profiles on Windows/macOS also
check the current Podman machine's SSH connection: a working engine API alone
cannot prove Aspire's file-copy path works. KIND does not require that unrelated
machine-copy connection. Its preflight requires KIND, kubectl and Helm in both modes. Docker is not required when Podman is selected.

Commerce, development and sentinel reject missing, malformed, loopback and wildcard advertised
addresses, and DNS names without a usable IPv4 resolution. This validates host-side
prerequisites; it cannot prove container-to-host routing before the topology exists.
The actual Sentinel E2E remains the proof of cross-host discovery and failover.
Each external probe and DNS resolution has a 20-second bound. Command output is
not copied into error messages because runtime configuration may contain credentials.
The checks neither start a runtime nor rewrite connections or machine configuration;
publish mode does not run local infrastructure probes.

## Try the Commerce stack

Use `dotnet dev-certs https --trust` with a current ASP.NET Core development
certificate valid for 127.0.0.1. Start with `bun run dev` to prepare the themed
Keycloak image and launch the HTTPS profile. IDE users should run
`bun run nx run keycloak-theme:container:build` before the first launch or after
theme changes. Allow the four migration processes to finish. The Next.js apps
run in development mode with hot reload. Use their exact dashboard URLs for
the registered Keycloak callbacks. Ports, organization IDs and passwords are
session specific.

1. In Aspire, reveal the secret parameter `commerce-password` for the seeded
   development users. Use `keycloak-password` only for the Keycloak console
   account `admin`.
2. Open **storefront**. Continue to Keycloak as `shared` or `dedicated`.
   Sign in as `multi` to switch between both tenants from the sidebar after login.
   Storefront starts with the first alias in alphabetical order.
   Checkout uses the local payment simulator. No real charge is made.
3. For staff access open **admin**. Use `shared-staff` or `dedicated-staff`,
   or the corresponding `-reader` account for read-only access. The interactive
   profile defaults to password-only login. To test MFA, start with
   `bun run dev:mfa` (which passes `--Commerce:RequireMfa=true`). Use **Enroll staff MFA** on **admin** first, set up an
   authenticator, then use the next code to sign in. Enrollment expires with
   this run. Start with `bun run dev` again for password-only login.
   The dashboard opens without a tenant. In **Orders**, choose the tenant by name.
   Both applications show the signed-in profile and **Log out** in the sidebar.
4. After payment and staff approval, use **Bind approved local placements**
   on **orders** in Aspire. The command simulates the operator's database
   binding. Record the matching placement UUID and evidence in Admin.
5. Open **Scalar** on **customer-gateway** for partner APIs or **admin-gateway**
   for staff APIs. Browse without credentials. Use the Keycloak authorization
   button to try a protected request. Use the 127.0.0.1 links from Aspire for
   the registered OAuth redirects.

The Commerce profile imports `commerce-customer` and `commerce-admin`,
configures authorization code + PKCE, and provisions separate auth and
service databases, placement databases and a standby. Keep the dashboard
private. Use only a trusted local container engine. The local Keycloak
container receives the development certificate and its private key for HTTPS.
Stop the stack with Ctrl+C or `aspire stop` before restarting it.

## Optional Stripe sandbox with Aspire

`bun run dev` and regular tests use the local payment simulator even when a
Stripe key is present. For Stripe Checkout use **`bun run dev:stripe`** in a
trusted workspace with the normal Commerce prerequisites. Never use live
keys. Keep only one development listener active against a shared Stripe
sandbox to avoid forwarding other checkouts' events to multiple stacks.

1. Use a dedicated [Stripe development sandbox](https://docs.stripe.com/testing/overview)
   shared by the development stacks. On startup the AppHost runs the
   [catalog seeder](../../tools/stripe/seed.mjs) before the Stripe listener.
   It verifies test mode, creates missing products and monthly USD prices from
   [catalog.json](../../tools/stripe/catalog.json) and reuses matching entries.
   No Dashboard setup is needed for the catalog. For a standalone check and
   setup, run `node tools/stripe/seed.mjs` from the repository root.
   If a price is inactive or conflicts with the catalog, resolve it explicitly.
   The seeder never transfers lookup keys or updates an existing price.

   | Lookup key                   | Price per month |
   | ---------------------------- | --------------: |
   | `postgres-shared-monthly`    |             $10 |
   | `postgres-dedicated-monthly` |             $30 |
   | `replicaReadAccess`          |              $5 |

2. Install the [Stripe CLI](https://docs.stripe.com/cli) if working outside
   the AiTools image. Provide `STRIPE_API_KEY` through the development
   environment's secret manager. Use a sandbox key with account, balance,
   product, price, customer, Checkout, subscription, invoice and payment
   evidence read access. The balance response confirms test mode even when
   the VM only sees a placeholder. Allow product and price creation for initial
   setup and repairs, plus creation of Checkout and Stripe CLI webhook sessions.
   You can remove catalog write access once all entries exist.
   Do not commit keys or pass them in arguments. The Docker Sandbox binding
   uses an API-host placeholder. The Coolify worker uses a private proxy
   at `TECK_STRIPE_API_BASE=http://127.0.0.1:8083` and the worker placeholder.
   Leave the override unset elsewhere. Do not log in interactively on agents.
3. Start the stack and wait for **Stripe sandbox listener ready** and the
   storefront. The AppHost owns `stripe listen`, uses the signing secret from
   that session and forwards events to Orders on its assigned loopback port
   at `/internal/billing/stripe/v1/webhook`. No public webhook or preset
   signing secret is needed. Stop the AppHost to release the listener.
4. Sign in, place an order and use a [Stripe test payment method](https://docs.stripe.com/testing).
   Verify that the order becomes paid after the signed event, then continue
   with the same staff approval and placement steps as for the simulator.
   Checkout returning to the storefront alone does not establish payment.
   For remote UI use the existing authenticated Commerce preview with
   `Commerce__StripeSandbox=true` set for that run only. Locally the HTTPS
   return endpoint redirects to the storefront on the original machine.

If you stop after a successful test, cancel any recurring test subscriptions
from the Stripe sandbox dashboard. The [manual CI smoke test](../delivery/ci.md#stripe-sandbox)
uses a separate account.

## Start only the Commerce applications you need

Use the usual Commerce prerequisites, including the Aspire CLI, development certificate, dependencies and container runtime. Run each command in its own terminal from the checkout root.

| Local command            | Multica environment | What starts                                                                          |
| ------------------------ | ------------------- | ------------------------------------------------------------------------------------ |
| `bun run dev:backend`    | `backend`           | Infrastructure, identity, Orders, Licensing, migrations and the Aspire dashboard     |
| `bun run dev:admin`      | `admin`             | Shared backend, Admin auth migration, Admin Gateway and Admin                        |
| `bun run dev:admin:mfa`  | `admin-mfa`         | Shared backend, Admin auth migration, Admin Gateway and Admin with staff MFA enabled |
| `bun run dev:storefront` | `storefront`        | Shared backend, customer auth migration, Customer Gateway and Storefront             |

The first command launches an isolated AppHost. Later commands in that checkout share the same data and credentials. Stop a command to release its application pair. The last command shuts the stack down. Keep Backend running to preserve the same session while switching UIs. Use `aspire ps` locally for the dashboard. The existing `bun run dev` still launches everything. Stop it before using the independent commands in the same checkout.

The first environment started for a checkout fixes the staff sign-in mode for the shared run. Start `admin-mfa` before `backend` or `storefront` to opt in to staff MFA. An MFA attachment to a password-only run is rejected instead of silently reusing it; stop every environment sharing the checkout before switching modes.

## Remote Commerce preview in Multica

Use a trusted checkout on the full WARP-enabled worker. Check `multica env list` and reuse running environments. Start the desired UI from the sidebar or run `multica env start admin` or `multica env start storefront`. The worker restores locked dependencies and builds the theme. Start `backend` separately to open the dashboard for the same run. Dashboard links for stopped pairs need their environment started first. Only dynamically generated WARP run IDs are supported; numbered preview slots and legacy `tecklab.dk` routes are rejected.

Enroll the reviewing device with GitHub in Cloudflare One Client and use Traffic
and DNS mode. Open the private HTTPS sidebar link in a browser using the system
resolver. Worker localhost links are internal.

For the Admin dashboard, open **backend** in the sidebar and reveal the Aspire
secret parameter `commerce-password`. Then open **admin** and sign in through
Keycloak as `shared-staff` or `dedicated-staff`. A fresh preview uses password-only
staff sign-in by default. Staff permissions still apply.

The first environment started for a checkout fixes the sign-in mode for the
shared run. To test MFA, start **Admin (MFA)** (`admin-mfa` in the sidebar or
`multica env start admin-mfa`) before any other environment in that checkout,
then attach `backend` and the other UI. Use **Enroll staff MFA** before signing
in. The launcher rejects an MFA Admin attachment to a password-only run instead
of silently reusing it. To return to password-only access, stop all environments
sharing that checkout and start **Admin** (`admin`) fresh. Restarting Admin
alone reuses a running backend and its realm.

Attach verified UI screenshots to Deliverables. Keep credentials, enrollment
codes, dashboard tokens and generated configuration out of screenshots and comments.

Each environment expires after four hours. Stop only your own environments. Capacity depends on worker resources. Each run has fresh hostnames and a shared issuer. Reopen from the sidebar after a restart. Never publish a public fallback when private DNS or Access fails.

## Infrastructure-only resource contract (`bun run dev:infra`)

- `postgres` hosts `application-db`, the initial database connection resource.
  Add separate `AddDatabase` resources for actual services as they are introduced;
  sharing a server does not mean sharing service schemas or migration ownership.
- `rabbitmq` supplies the AMQP connection; its management UI appears in the dashboard.
- `redis` supplies an authenticated Sentinel connection, backed by a primary, replica
  and three Sentinels. It must be consumed through the existing Sentinel-aware client.
- `keycloak` imports the `teck-local` realm. Its public `teck-web` client uses
  authorization code + PKCE S256, with redirects restricted to localhost:3000.
  Password grants and self-registration are disabled. There are no committed user
  passwords. Use the local administration UI to create development users.
  On first import, Aspire and both KIND modes combine the customer and admin
  Orders policies from `Identity/Authorization` on `commerce-orders-http`.
  Assign the matching realm and client roles to development users explicitly.
  Keycloak skips existing realms on startup. Restarting alone will leave an
  existing realm unchanged.

Attach future application projects with Aspire `WithReference` and `WaitFor` in the
composition. Map the Keycloak realm authority to the application's existing JWT
configuration, not the master realm. Do not replace service integration Testcontainers
with Aspire. Test [Orders and Licensing](../architecture/service-structure.md#layout) independently in their
service integration projects. Use [assembled tests](../testing/strategy.md) for user journeys.

Use Aspire CLI 17.0.2 with the matching AppHost, PostgreSQL and RabbitMQ packages.
AppHosts that launch .NET projects with `AddDotnetProject` reference `Aspire.Hosting.Dotnet`.
The Commerce E2E fixture builds its four hosts through project references before starting
the isolated test environment. Aspire runs those builds with `dotnet run --no-build` so
the test home and test CA do not need access to NuGet.
The Keycloak integration and Community Toolkit KIND package remain preview dependencies.
See [central package versions](../../Directory.Packages.props) for the exact pins.

## Kubernetes verification

Install KIND 0.33.0, kubectl 1.37.2 and Helm 4.1.4 on the same host as the AppHost. The cluster
node image is pinned to Kubernetes 1.37.0 by digest. CI installs and checksum-verifies
the tools. KIND supports Docker/Podman; when necessary select the same engine with
`KIND_EXPERIMENTAL_PROVIDER`. Do not point the AppHost at a production kubeconfig.

### Full and sandbox modes

The same kind profile uses TECK_KIND_MODE to select its networking:

| Value         | Network                               | Mesh                                 |
| ------------- | ------------------------------------- | ------------------------------------ |
| unset or full | Cilium 1.20.6, standard kube-proxy    | Istio 1.32.2 ambient, Istio's own CA |
| sandbox       | KIND's default kindnet and kube-proxy | None                                 |

Full is the normal Windows/Linux default; it requires a suitable Linux container
host kernel (WSL2 on Windows). Check `TECK_KIND_MODE` in the environment that
launches the AppHost. To select reduced networking explicitly, set
`TECK_KIND_MODE=sandbox` before launch. A typo fails startup. The AppHost
never downgrades a failed full run. Switching modes requires a fresh cluster.
This setting only applies to the Aspire kind profile.

Full mode disables kindnet before cluster creation and installs Cilium, Istio base,
istiod, Istio CNI and ztunnel in order through upstream Aspire/Helm resources.
Cilium keeps kube-proxy, permits CNI chaining and disables BPF masquerading for
Istio compatibility. Application manifests wait for the mesh and common platform controllers. Installation
waits are bounded; full-mode failures identify the dependency and do not fall back
to sandbox mode. Toolkit 13.6 rejects sibling WaitFor annotations under a common
KIND parent, so the ordering uses its supported BeforeResourceStarted lifecycle
callback and resource notifications instead. Named kubectl rollout checks are
required because the generic Helm health check treats zero label matches as healthy.

Application namespaces must explicitly opt into ambient with
istio.io/dataplane-mode: ambient; enforce STRICT PeerAuthentication and the intended
AuthorizationPolicy in the actual application/platform manifests. Installing the
mesh does not by itself enforce application mTLS/default-deny policy. Both modes also
install the [common KIND platform](../platform/kind.md): Gateway API, kgateway, cert-manager,
CloudNativePG, OpenBao Operator and Argo Rollouts. Argo CD and Kargo
are deliberately absent.

Docker Sandboxes 0.53.0's Windows kernel still lacks IPv4 multiple routing tables
and Cilium kernel prerequisites. Sandbox mode is for application/manifest tests
that do not assert those platform features; full-mode security/network behavior
must be tested on a supported host. Never skip a required mesh assertion and call
it a passed sandbox test.

The `kind` launch profile uses a stable `teck-cloud-dev-*` name derived from the
checkout path and `Kind:Lifetime=persistent`. Stopping the AppHost leaves this
development cluster and its data in place; the next launch reuses it. An explicit
`Kind:Name` override must belong to this checkout and must not target another
developer or production cluster. To start clean, delete only the owned KIND
cluster after verifying its name with `kind get clusters`, then start
`bun run dev:kind` again. Switching `TECK_KIND_MODE` between full and sandbox
requires this clean recreation because the CNI cannot be changed in place.

The Kubernetes E2E suite explicitly uses `Kind:Lifetime=session`, a unique cluster
name and its own kubeconfig, so it still cleans up after each run. It disables the
host identity port mapping; its gateway assertions run inside the cluster. This
lets the E2E cluster coexist with the persistent development cluster.

### Keycloak in the KIND profile

`bun run dev:kind` builds the themed Keycloak image only when its source
fingerprint changes, loads it only when the cluster has a different image ID,
and restarts an existing Keycloak Deployment after a changed image is loaded.
The `identity-prepared` resource prepares the image and bootstrap inputs alongside
the platform chart installs.
It then applies `deployment/local/identity`. Identity waits for cert-manager,
kgateway, CNPG, the Keycloak operator and, in full mode, the ambient mesh.
The remaining operators install in parallel and form the separate
`platform-ready` barrier for application candidate manifests.

With Podman, the image is exported with `podman save` and loaded through
KIND's `image-archive` command because KIND's `docker-image` command still
calls the Docker CLI. Local images and manifests use matching `localhost/teck/`
tags. The overlay includes a CNPG database, a Keycloak Deployment,
the Hostzero Keycloak operator's instance and realm resources, a certificate, and a
kgateway route. This follows the same ownership split as `Teck.GitOps` local:
Hostzero manages the realm settings through the Admin API; the shared realm import
supplies clients, authentication flows and Orders permissions. The operator does not create the
Keycloak server or database. In full mode, the operator namespace joins ambient mesh before Helm installs the operator, so its Admin API calls satisfy Keycloak's mTLS policy. Sandbox mode leaves that namespace unmeshed. Aspire waits for the database, Keycloak, operator
resources, and Gateway before deploying candidate manifests.

Open `https://localhost:18443/admin/` after the identity-ready resource
is running. The KIND node maps the Gateway's NodePort to loopback only. This
Aspire profile uses `localhost` because nested `.localhost` names are not resolved by
Windows on every developer machine; the GitOps cluster keeps its own hostname. The local CA
is disposable and not automatically trusted by the browser. A one-off browser
exception for this loopback-only session is possible; automated tests instead trust the
current cluster CA and never disable certificate checks. Do not install this disposable
CA in the system-wide trust store. The administrator user is `admin`; its
generated password is stored as the secret Aspire parameter
`Parameters:kind-keycloak-admin-password` in local AppHost user secrets. Do not copy
that password into source, a command line, or logs.

Set `--Kind:Identity=false` only for infrastructure-only tests that intentionally
omit identity. The E2E suite keeps identity enabled and sets
`--Kind:IdentityBuild=false` after its image-build target runs. Both full and sandbox
modes install identity. Full mode additionally protects the Keycloak workload with
ambient mTLS and a namespace allow policy; sandbox mode does not claim mesh security.
To deploy an actual application, set `Kind:Manifests` to an absolute path or a path
relative to the AppHost directory, for example `../../../deployment/local` once that
overlay exists. Aspire applies the real Kustomize overlay or manifest directory
using the cluster-specific kubeconfig and server-side apply. Container images must
already be reachable from that cluster (for example a local registry), or be loaded
with KIND's supported image loading workflow before application deployment.
No alternative application manifests are generated by this foundation.

`tests/e2e/kubernetes/Kind.E2ETests` verifies infrastructure and operator behavior:
it applies an ambient-labelled test namespace and Job, proves a pod executes with
working cluster DNS, then verifies deletion. Full mode additionally checks Cilium
and ztunnel rollout and the pod's ambient redirection annotation. Sandbox mode
checks kindnet rollout and the absence of an Istio namespace; the namespace label
is inert without the mesh. The smoke Job alone cannot prove mTLS or authorization.
CI runs the suite once per [selected mode](../delivery/ci.md#kind-policy). It also exercises
the [common platform](../platform/kind.md#behavioral-proof) and deployed identity
fixtures. Use [Commerce E2E](../testing/strategy.md) for the assembled application journey.

## Verification

- `bun run test`: unit and architecture checks.
- `bun run test:integration`: focused real-dependency Testcontainers tests.
- `bun run test:e2e` runs the Aspire Commerce, identity and Sentinel suites.
- `bun run test:kubernetes` runs the isolated Aspire/KIND suite.
- `bun run coverage` collects [optional .NET diagnostics](../testing/coverage.md).
- `bun run security:audit`: NuGet and Bun dependency checks.

Validation on 2026-11-14 passed both full and sandbox modes in separate disposable
clusters on the Windows/Podman WSL2 host. Full mode verified named component
rollouts, enabled ambient redirection on the live smoke pod, DNS and Job completion.
Reduced mode verified kindnet and no Istio namespace. Every test cluster was removed;
the existing Docker Sandbox and its persistent cluster were untouched. This proves
the two profiles on WSL2, not a fresh image build or an in-sandbox runtime test.
The expanded platform runs passed in 3m53s (sandbox) and 4m35s (full), including
CA-validated gateway HTTPS, Argo Rollouts, real CNPG persistence, authenticated
Redis Sentinel discovery/read-write and automatic OpenBao initialization/unsealing.
All 23 AppHost unit tests passed. See [validation evidence](../archive/validation-foundation.md).

References: [Aspire KIND](https://aspire.dev/integrations/compute/kind/kind-host/),
[Aspire Keycloak](https://aspire.dev/integrations/security/keycloak/),
[KIND quick start](https://kind.sigs.k8s.io/docs/user/quick-start/),
[Cilium on KIND](https://docs.cilium.io/en/stable/installation/kind/),
[Istio ambient prerequisites](https://istio.io/latest/docs/ambient/install/platform-prerequisites/),
[Istio chart registry migration](https://istio.io/latest/blog/2026/retirement-of-gcp/).
