# Staff grant provisioning and revocation runbook

Commerce Admin staff access is an Orders-owned, positive grant mapping in the
authoritative Orders primary database. Keycloak continues to authenticate the
staff principal, assign the staff roles and own the customer organization UUID,
display name and active state. A grant never creates an organization, assigns
a Keycloak role or follows organization membership.

## Storage and procedure

The additive `orders_authorization."StaffGrants"` relation is keyed by the exact trusted
admin issuer, the immutable staff subject, the canonical customer organization
UUID and one operation permission: `CommerceOrdersRead`,
`CommerceOrdersDecide` or `CommercePlacementRecord`. Orders reads the current
grant on every request, including requests that carry a previously issued
token. Each actor is capped at 32 distinct organizations; the procedure
serializes grants per actor and rejects a 33rd organization atomically, and a
read of an oversized set fails closed with `503 dependency_unavailable`.

The Orders DB operator owner connection applies changes through the versioned
transactional procedures added by the `AddOrdersStaffTenantGrants` migration.
They record the actor, reason or approval reference, action and resulting grant
change in `orders_authorization."StaffGrantAudit"` in the same transaction.
Execute privileges are revoked from `PUBLIC`; the Orders runtime login receives
schema `USAGE` and only `SELECT` on `orders_authorization."StaffGrants"`. It
cannot read the audit table, insert, update, delete, change schema, own objects,
or run the provisioning procedures.

- `orders_authorization.grant_staff_permission(actor, reason, issuer, subject, tenant_id, permission)`
  returns whether a new grant was inserted. Repeating an existing grant records
  an unchanged audit row and does not consume capacity.
- `orders_authorization.revoke_staff_permission(actor, reason, issuer, subject, tenant_id, permission)`
  returns whether a grant was removed.
- `orders_authorization.revoke_staff_subject(actor, reason, issuer, subject)` removes every
  grant for an offboarded principal and returns the number removed.

The exact issuer is the configured `Commerce:Identity:AdminIssuer` value
without a trailing slash. The subject is the validated staff token `sub`
claim. The organization UUID is the lowercase canonical Keycloak organization
UUID. Example operator call (pass values as bind parameters, never string
interpolation):

```sql
SELECT orders_authorization.grant_staff_permission($1, $2, $3, $4, $5, $6);
SELECT "Issuer", "Subject", "TenantId", "Permission"
FROM orders_authorization."StaffGrants"
WHERE "Issuer" = $3 AND "Subject" = $4
ORDER BY "TenantId", "Permission";
```

## Owners and change triggers

- **Commerce Foundation project lead:** approves the initial roster and every
  later onboarding, assignment change or offboarding by actor, organization and
  operation.
- **Commerce identity operator:** verifies the staff issuer, immutable subject,
  required role and canonical organization UUIDs against Keycloak.
- **Authorized Orders DB operator:** applies the approved change through the
  procedures above using the owner connection and verifies the committed grants
  against the approval before marking the access change complete.

Revoke removed organizations or operations, or all grants for offboarding, then
add only newly approved grants. Do not edit the tables directly. No role, group
or organization membership creates a grant automatically, and there is no
privileged request-path write, public entitlement endpoint or sync service.

## Migration, verification and enforcement sequence

1. **Hold staff ingress.** The Commerce release owner holds both legacy staff
   routes and the new discovery routes before deploying the release.
2. **Apply the additive migration.** The Orders DB operator runs the Orders
   Host `--migrate` migration (`AddOrdersStaffTenantGrants`). Existing orders
   and audit rows are preserved; the migration creates no grants.
3. **Provision and verify the approved roster.** The Orders DB operator
   provisions each approved grant with `grant_staff_permission` and the Orders
   owner verifies the committed `orders_authorization."StaffGrants"` rows and audit entries
   against the approval.
4. **Deploy enforcement.** Deploy Orders with the staff grant guard active and
   verify allowed and denied requests for both legacy and discovery routes
   through the gated path.
5. **Reopen staff ingress and expose the new navigation.** If provisioning or
   verification is incomplete, keep staff ingress closed; do not bypass the
   guard or seed implicit grants.

The additive migration is safe to roll back by removing the new UI and
discovery routes while retaining the tenant checks on legacy detail and action
routes and keeping the grant data. If the guarded provider cannot be retained,
hold staff ingress until it is restored; never roll back to broad staff
access.

## Disposable environments

Fixtures migrate the Orders primary, seed explicit synthetic grants through the
same procedures, verify the committed rows and only then start the guarded
Orders host or release fixture staff traffic. Aspire development and the
Commerce lifecycle seed tier-scoped staff and reader grants after migration and
before Orders starts.
