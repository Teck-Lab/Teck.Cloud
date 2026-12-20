# Review the login theme in Multica

For a private review of uncommitted changes, use a dedicated Linux worker checkout with a running Teck preview connector. A worker operator sets up its Cloudflare Access hostname before this workflow.

1. Install the repository dependencies with `bun install --frozen-lockfile`.
2. Run `bun run preview:prepare` once in this checkout. This creates a local `.multica/environments.toml` from the tracked template. It refuses to overwrite an existing declaration. The link uses the worker hostname, a random checkout ID and the port Multica assigns.
3. In an issue-bound agent run, execute `multica env start login`. You can also start the declared environment from the sidebar after Multica discovers it. Keep the checkout available.
4. Open **Environments → Teck.Cloud login theme (sample data)**. Sign in to Cloudflare Access when prompted. The page renders the theme with sample data. Do not enter real credentials. Refresh after a rebuild.
5. Stop the environment from the sidebar or run `multica env stop login` inside the issue run. Multica also stops it after four hours. Use a fresh checkout for a different issue.

The preview builds an independent entry in memory and serves only bundled assets, the favicon and theme logo. It exposes no real identity provider, database or development server. Test real authentication separately with the existing disposable Keycloak integration and browser tests.

The worker gateway must be running for remote viewing. Local readiness confirms the bundle is built. It cannot confirm Cloudflare login or routing. The machine running the worker must stay online during review.
