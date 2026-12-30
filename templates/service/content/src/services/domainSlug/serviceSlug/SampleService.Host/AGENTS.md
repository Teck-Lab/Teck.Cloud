# SampleService Host

Follow `docs/identity/keycloak-authservices.md` for protected FastEndpoints and `docs/architecture/service-structure.md` for transport placement. Keep FastEndpoints validators transport-only and optional; omit them when binding enforces shape. Translate Application validation failures separately from expected ErrorOr results and configure private ingress, trusted identity, tenant directory and connection strings through deployment. Keep gateway exposure and Keycloak provisioning explicit.
