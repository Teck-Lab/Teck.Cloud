# Common KIND platform

The Aspire `kind` profile installs these components in **both full and sandbox modes**.
Only the Cilium/Istio networking layer differs. Start through the existing `bun run dev:kind`
entry point or the IDE; no separate bootstrap script or Terraform is required.
The local development cluster is persistent for the same checkout; E2E/CI use
unique disposable session clusters. Keep both separate from existing user clusters.

| Component                  | Pinned chart / release  | Purpose                                               |
| -------------------------- | ----------------------- | ----------------------------------------------------- |
| Gateway API                | 1.7.0 experimental CRDs | Standard APIs plus experimental resources and fields  |
| kgateway and its CRDs      | 2.5.3                   | Envoy gateway controller and on-demand proxies        |
| cert-manager               | 1.21.4                  | Certificate issuance and renewal                      |
| CloudNativePG              | DHI chart 0.30.0        | PostgreSQL Cluster reconciliation                     |
| Hostzero Keycloak Operator | chart 0.14.0            | Reconciles local Keycloak realm through its Admin API |
| KubeBao OpenBao Operator   | 0.6.1                   | OpenBao cluster lifecycle and tenant onboarding       |
| Argo Rollouts              | DHI chart 2.44.2        | Progressive delivery independent of Argo CD           |

Versions are configured in `KindCommonPlatform.cs` and the Gateway API Kustomization.
Gateway API uses the pinned experimental bundle, which includes the standard APIs
plus experimental resources and fields. Individual features still require controller
support; experimental APIs can change between releases.
The DHI charts supply cert-manager, CloudNativePG and Argo Rollouts. The full
profile also uses the DHI Cilium and Istio ambient charts. kgateway uses the
upstream chart with a DHI controller. Argo CD and Kargo are absent here.

## Registry login

Use a dedicated read-only DHI account for the container runtime, Helm and KIND.
Create a protected Docker config with just the inline dhi.io login. KIND mounts
that file read-only on each node for kubelet. Keep it outside the checkout for
the lifetime of the cluster. In Bash with Docker, use the following commands
after setting DHI_USERNAME and DHI_PASSWORD in your shell.

```bash
export DOCKER_CONFIG="$HOME/.config/teck-dhi"
install -d -m 700 "$DOCKER_CONFIG"
printf '%s' "$DHI_PASSWORD" | docker login dhi.io --username "$DHI_USERNAME" --password-stdin
export TECK_DHI_CONFIG="$DOCKER_CONFIG/config.json"
export HELM_REGISTRY_CONFIG="$TECK_DHI_CONFIG"
unset DHI_USERNAME DHI_PASSWORD
```

With Podman, use its regular login for local builds and create the dedicated
file with `podman login --compat-auth-file "$TECK_DHI_CONFIG" dhi.io`.
A config that delegates authentication to the host credential manager will
not work inside a node. Recreate existing local clusters to pick up new mounts.

## Readiness and ownership

Aspire installs Gateway API with server-side apply and waits for CRD establishment.
kgateway's own CRD chart precedes its controller. Full mode's mesh also waits for
Gateway API. cert-manager, CNPG, OpenBao Operator and Argo
Rollouts can install while the full-mode Cilium/Istio chain starts. The Keycloak
operator waits for its ambient-enabled namespace in full mode. A
`platform-defaults` resource waits only for cert-manager before applying the
local CA. Identity waits for its own controllers and mesh. After the CNPG rollout,
the API server must accept a server-side dry run of the identity database manifest.
Only connection refusals and missing endpoints for the CNPG webhook are retried,
for up to one minute. Candidate manifests
wait for the separate `platform-ready` barrier covering every operator. Errors
and deadlines fail startup; they never select a smaller platform silently.

Both modes require Helm, KIND and a compatible kubectl. Check the installed
tools and access to the required registries in the runtime running the test.
See [local development](../development/local-development.md) for mode selection and prerequisites.

Chart URLs are pinned and do not require adding global
Helm repository aliases. If an existing Helm configuration references missing repository
index caches, repair that configuration with Helm's supported repository commands; this
AppHost does not rewrite the developer's global Helm configuration.

The platform installs operators. The identity overlay owns its CNPG Cluster,
Keycloak Deployment, Hostzero KeycloakInstance and KeycloakRealm. Application
manifests own database clusters, OpenBao tenants, OpenBao clusters and Rollouts.
The platform proof installs the DHI Valkey chart 1.1.1 directly with three
data pods and three Sentinels. It uses separate generated passwords for the
data connection and the named Sentinel user. OpenBao namespaces
must be onboarded before creating their clusters; preserve the operator's admission and
RBAC enforcement. OpenBao needs API-server egress after Service translation as well
as the Service VIP. Supply the actual endpoint IPs in spec.network.apiServerEndpointIPs;
with Cilium also use spec.network.apiServerEgress.mode=Cilium and port 6443. The proof
discovers the owned cluster endpoint dynamically, never a hard-coded developer IP or
an unrestricted egress rule. No root tokens or unseal keys are committed or printed.

## Certificates and gateway access

cert-manager creates a disposable, self-signed root CA in its namespace and exposes the
`teck-local-ca` ClusterIssuer. Use explicit Certificate resources referencing that issuer
and Gateway HTTPS listeners referencing their TLS Secrets. The CA is **not automatically
trusted by Windows/Linux or browsers**. A test/client must explicitly trust its CA
certificate. Never bypass verification or import this disposable CA globally.

kgateway installs the `kgateway` GatewayClass. Actual gateways and routes belong in the
application's local overlay, including customer/admin separation when those gateways are
implemented. The installer does not expose an unauthenticated public gateway or invent
an application deployment. KIND has no cloud load balancer by default: external access
needs a deliberate KIND port mapping or a supported local load-balancer solution.
The identity overlay uses a loopback-only port mapping from host 18443 to node 30443;
see [local Keycloak access](../development/local-development.md#keycloak-in-the-kind-profile).
The platform proof exercises in-cluster HTTPS through the real proxy.

Argo Rollouts blue/green service switching works without Argo CD. Gateway API weighted
canary routing additionally needs the upstream Rollouts Gateway API traffic-router plugin
and corresponding Rollout configuration; that plugin is not yet installed by this profile.

## Behavioral proof

The Kubernetes E2E suite creates actual operator-managed resources in its own test cluster:

- A cert-manager leaf certificate signed by the local CA, a kgateway HTTPS Gateway and
  HTTPRoute, and a blue/green Argo Rollout serving the expected body through TLS validation.
- A CNPG PostgreSQL instance that creates a table, commits a row and reads it back.
- Authenticated Valkey replication with three Sentinels. The probe discovers the primary
  through Sentinel and writes/reads a value through that address.
- An OpenBao tenant and OpenBao 2.7.2 Development-profile cluster with target-bound controller JWTs,
  self-initialization, operator-managed TLS and an initialized, unsealed health check.

These fixtures live in the test suite, not application deployment overlays. They prove
operator integration, not application correctness, database disaster recovery, production
hardening, mesh authorization or Redis failover (the separate Aspire Sentinel suite tests
failover). OpenBao's Development profile is for this disposable test only. The operator's
API remains pre-GA; do not treat this local proof as production qualification.

Sources: [kgateway Helm](https://kgateway.dev/docs/envoy/latest/install/helm/),
[cert-manager Helm](https://cert-manager.io/docs/installation/helm/),
[CNPG charts](https://github.com/cloudnative-pg/charts),
[DHI Valkey chart](https://hub.docker.com/hardened-images/catalog/dhi/valkey-chart),
[OpenBao Operator](https://docs.kubebao.org/docs/get-started/).
