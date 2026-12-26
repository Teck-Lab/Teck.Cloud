# Frontend structure

An application in `src/apps/<app>/` owns its routes, page composition, framework
configuration and dependencies. Put reusable packages under `src/packages/`.
Each app and package declares its own dependencies in `package.json`. Use
`workspace:*` for dependencies inside the repository.

## Shared frontend packages

- `@teck/design-tokens` owns the platform-neutral palette. Edit `tokens.json`.
  The build generates CSS for web and JavaScript for native clients.
- `@teck/styles` owns web typography, spacing, control dimensions and the
  Tailwind preset. Import `@teck/styles/css` after any starter styles and
  use `@teck/styles/tailwind` as a preset. Include the UI sources in content scanning.
- `@teck/ui` provides source-only React DOM components and blocks. Web apps
  compile the TSX and own page layouts, validation and service interactions.
- `@teck/ui-native` provides React Native components and blocks using the
  same neutral tokens. Keep native dependencies out of web bundles.

For Storefront and Admin, reuse the components in `@teck/ui` first. When a
control is missing, add the shadcn/ui `base-nova` component to the shared
package and use its built-in variants, tokens and Lucide icons. Keep layout
spacing in the consuming view. Add custom controls or style overrides only
for behavior or design requirements the shared components cannot express.

The Keycloak theme's Docker build context and source fingerprint include
`design-tokens`, `styles` and `ui`. Declare workspace dependencies for each
consumer and check Nx affected selection for each shared input.

## Application boundaries

Storefront and Admin keep [authentication](../services/commerce/web.md),
secrets and authenticated gateway calls on the server. Their generated types in
`src/server/commerce/api.generated.ts` come from the corresponding
[HTTP contract](../../contracts/commerce/http/v1/). Run
`bun run generate:commerce-api --app storefront` or
`bun run generate:commerce-api --app admin` after changing the input.

Keep business orchestration in the application. Share platform-neutral types or
logic separately from view components. The Keycloak theme owns its login screens
and consumes the shared web design system.

Check the [Nx graph](overview.md#nx-project-graph) when introducing a shared
input. Exercise reusable components with the affected consumers and reserve
[assembled browser tests](../testing/strategy.md) for user journeys.
