# Reviewing Commerce in Multica

Use a dedicated Linux worker and a fresh checkout for each task. Multica starts applications in that checkout. OpenTofu is only used on the operator workstation to provision the worker's Cloudflare routes. Coolify browsers, a KIND cluster and cloud account tokens are unnecessary.

| Environment | What to review |
| --- | --- |
| storefront | Next.js layout and basket editor with sample plans. Edits reset on refresh. |
| admin | Next.js layout and orders table with sample orders. |
| api | Search and expand operations and schemas from both OpenAPI contracts. No live API calls. |
| commerce | Both real Next.js apps with disposable Keycloak, customer and staff gateways, Orders, Licensing, PostgreSQL, Redis and RabbitMQ. Payment and placement use fixture substitutes. |

## Worker preparation

The operator enables `-Commerce` in Teck.Terraform's Windows preview connector. Verify Access challenges on the exact named origins first. The worker needs the existing AiTools preview kit. A checkout can own each named environment only once per worker. Different roles can run together. Use different workers across trust boundaries.

1. Run `bun install --frozen-lockfile`. For the full stack also run `dotnet restore Teck.Cloud.slnx --locked-mode`. Use the repository SDK, a compatible Aspire CLI bundle and Docker on the worker.
2. Run `bun run preview:commerce prepare`. This appends four declarations to the ignored Multica file and refuses duplicate names. If using the optional login theme, prepare that first. Use `bun run preview:commerce prepare --hot` instead for sample component work. Only use hot reload on trusted branches. Development builds may send diagnostics and source information to the authorized reviewer.
3. For the full stack, run `bun run preview:commerce build` first and after code changes. The command builds the Next.js apps, Commerce lifecycle and local Keycloak image. If Aspire cannot locate DCP, point `AspireCliBundlePath` at the matching extracted version directory containing `dcp`, `managed` and `dashboard`. Use `TECK_REDIS_ADVERTISED_HOST` to override the Docker bridge address if necessary.
4. In an issue-bound run use e.g. `multica env start storefront` or `multica env start commerce`. Open the corresponding Environments link. A cold Aspire run can take several minutes. Readiness is local and cannot confirm the external Access policy.
5. For Commerce, open the Storefront from the dashboard. Use the same username and organization alias, either `shared` or `dedicated`. The environment log gives the private worker file containing the temporary password. Retrieve it directly on the worker. Never paste it into chat or logs. For Admin, follow the dashboard's enrollment link with `shared-staff` or `dedicated-staff`, enroll a test authenticator and use a fresh code on sign-in. The dashboard lists the generated tenant IDs. The fixture retains its normal staff assurance requirement.
6. Stop with `multica env stop commerce` or the matching sidebar action. Multica and the launcher cap each run at four hours. Close old tabs and clear the disposable session before reusing a role. A forced worker shutdown can leave stale sockets. Check for running owners before cleaning them up.

For a worker-only sample without Cloudflare, run `MULTICA_PORT=47612 bun run preview:commerce storefront` on Linux. Open the printed localhost link inside the same worker. Substitute `admin` or `api` as needed. Use `--hot` for component hot reload. The sample entry and layout are copied at startup, so restart after editing them. The real applications and server actions belong to `commerce`.

## Verification

Run `node --test tools/commerce-preview.test.mjs`, `bun run test:tooling` and the [Commerce E2E suite](testing.md). The preview never produces CI evidence. Verify that a stale checkout link fails, that the two gateway checks are ready, and that the browser returns from Keycloak to the catalog. Check anonymous access separately at the Cloudflare edge. Never expose the Aspire dashboard, DCP, Keycloak administration, fixture control channel, databases or raw service ports.
