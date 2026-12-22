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

# Vendor-supported RHEL 9.9 package layer pinned to the build with the glibc and
# sqlite-libs security fixes. The final stage overlays it on the Keycloak base.
FROM docker.io/redhat/ubi9-minimal@sha256:86638b0af48c43458a1f8ea850d0847137359b95d0db1615672affd49bf4e88b AS os
FROM quay.io/keycloak/keycloak:26.8.2-5@sha256:8671e6d0c04be1cbad611282a4f01180c548af08a2b028686b00245e90c24406 AS keycloak-build
COPY --from=theme --chown=keycloak:keycloak /source/guava-33.7.2-jre.jar /opt/keycloak/lib/lib/main/com.google.guava.guava-33.6.0-jre.jar
COPY --from=theme --chown=keycloak:keycloak /source/src/apps/keycloak-theme/dist_keycloak/teck-keycloak-theme.jar /opt/keycloak/providers/teck-keycloak-theme.jar
COPY --from=theme --chown=keycloak:keycloak /source/src/apps/keycloak-theme/LICENSE /opt/keycloak/providers/teck-keycloak-theme.LICENSE
USER 1000
RUN /opt/keycloak/bin/kc.sh build --db=postgres --health-enabled=true --metrics-enabled=true --features=opentelemetry
FROM quay.io/keycloak/keycloak:26.8.2-5@sha256:8671e6d0c04be1cbad611282a4f01180c548af08a2b028686b00245e90c24406
USER root
COPY --from=os / /
RUN { grep -q '^keycloak:' /etc/group || echo 'keycloak:x:0:root' >> /etc/group; } && { grep -q '^keycloak:' /etc/passwd || echo 'keycloak:x:1000:0:keycloak user:/opt/keycloak:/sbin/nologin' >> /etc/passwd; }
COPY --from=keycloak-build /opt/keycloak/ /opt/keycloak/
USER 1000
ENTRYPOINT ["/opt/keycloak/bin/kc.sh"]
CMD ["start", "--optimized"]
