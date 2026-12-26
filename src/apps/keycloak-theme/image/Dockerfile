# syntax=docker/dockerfile:1
FROM dhi.io/bun:1.4.5-dev@sha256:a72f305e166eed976ba47f056efa104e84451aeb0ad4ceecb892690add58cc34 AS bun
FROM dhi.io/node:24.24.0-dev@sha256:1768ca7c158633f89c418ad06a1957d6d8bdce3c9b1b0b3f18ca06e02aeec44e AS node
FROM dhi.io/maven:3.10.3-jdk21-dev@sha256:28259886365011c1f3eb33cddccdb9e017356de3e1458faab1f42a28dd129bbd AS theme
COPY --from=bun /usr/local/bin/bun /usr/local/bin/bun
COPY --from=node /usr/bin/node /usr/local/bin/node
COPY --from=node /usr/lib/nodejs/ /usr/lib/nodejs/
RUN ln -s /usr/lib/nodejs/npm/bin/npm-cli.js /usr/local/bin/npm && ln -s /usr/lib/nodejs/npm/bin/npx-cli.js /usr/local/bin/npx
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
