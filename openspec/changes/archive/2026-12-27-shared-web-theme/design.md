## Design

Keep the palette neutral in design-tokens. Put web CSS and the Tailwind preset in styles, and source-only React controls in ui. Keycloak uses its pinned application wrappers and consumes these packages through the workspace. It keeps realm and authentication behavior local. Include every input in the Docker context and source fingerprint. Restore the original starter modules and imports together to roll back.

## Verification plan

On the proposed checkout, run frozen Bun installation, UI rendering tests and a theme production build. Check a temporary shared CSS, token and component change in the generated assets and confirm Nx selects the theme and identity tests. In Actions the existing image job must build the affected candidate and the identity tests must pass before merge.
