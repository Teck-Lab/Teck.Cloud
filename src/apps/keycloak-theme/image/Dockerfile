# syntax=docker/dockerfile:1
FROM oven/bun:1.4.1@sha256:9e123d5fc069e29d519fd4c981afb61b8542ac80274771961136db1e4538d53e AS bun
FROM node:24.18.0-bookworm-slim@sha256:6f7b03f7c2c8e2e784dcf9295400527b9b1270fd37b7e9a7285cf83b6951452d AS node
FROM maven:3.9.16-eclipse-temurin-21@sha256:99e61abcff91a9b1333463bd8451fb18495d6eba9250ac66a338b518f8278320 AS theme
COPY --from=bun /usr/local/bin/bun /usr/local/bin/bun
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/npm
RUN ln -s /usr/local/lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm && ln -s /usr/local/lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx
WORKDIR /source
COPY package.json bun.lock ./
COPY tsconfig.base.json ./
COPY src/apps/keycloak-theme ./src/apps/keycloak-theme
COPY src/packages/design-tokens ./src/packages/design-tokens
COPY src/packages/styles ./src/packages/styles
COPY src/packages/ui ./src/packages/ui
RUN bun install --frozen-lockfile --ignore-scripts
WORKDIR /source/src/apps/keycloak-theme
RUN bun run typecheck && bun run build
RUN sh ./image/resolve-theme-artifacts.sh

FROM dhi.io/keycloak:26.8.4-debian13@sha256:4e7d8d8faa03d2bde0b555e057f11b6e80f3d936bf7d8d05ce3f1dba45967e22 AS keycloak-build
COPY --from=theme --chown=65532:65532 /source/src/apps/keycloak-theme/dist_keycloak/teck-keycloak-theme.jar /usr/share/keycloak/providers/teck-keycloak-theme.jar
COPY --from=theme --chown=65532:65532 /source/src/apps/keycloak-theme/LICENSE /usr/share/keycloak/providers/teck-keycloak-theme.LICENSE
USER 65532:65532
RUN /opt/keycloak/bin/kc.sh build --db=postgres --health-enabled=true --metrics-enabled=true --features=opentelemetry \
    --http-relative-path=/ --http-management-relative-path=/
FROM dhi.io/keycloak:26.8.4-debian13@sha256:4e7d8d8faa03d2bde0b555e057f11b6e80f3d936bf7d8d05ce3f1dba45967e22
# /opt/keycloak is a symlink in DHI. Preserve it and the original runtime filesystem.
COPY --from=keycloak-build /usr/share/keycloak/providers/ /usr/share/keycloak/providers/
COPY --from=keycloak-build /usr/share/keycloak/lib/quarkus/ /usr/share/keycloak/lib/quarkus/
USER 65532:65532
ENTRYPOINT ["/opt/keycloak/bin/kc.sh"]
CMD ["start", "--optimized"]
