# syntax=docker/dockerfile:1
FROM dhi.io/dotnet:11.0.101-sdk-debian13@sha256:7fb38a0a9cf9a26c6b174afbe0fccef0165b09e4510666844a55e5e83101c17b AS build
WORKDIR /source
ARG TECK_DELTA_AUDIT=false
COPY global.json nuget.config Directory.Build.props Directory.Packages.props stylecop.json .editorconfig ./
COPY tests/fixtures/Identity.ClusterProbe ./tests/fixtures/Identity.ClusterProbe
COPY tests/e2e/web/Identity.E2ETests/IdentityProvisioner.cs ./tests/e2e/web/Identity.E2ETests/IdentityProvisioner.cs
COPY tests/fixtures/Identity.TestHost/Assets/index.html ./tests/fixtures/Identity.TestHost/Assets/index.html
RUN dotnet restore tests/fixtures/Identity.ClusterProbe/Identity.ClusterProbe.csproj --locked-mode
RUN dotnet publish tests/fixtures/Identity.ClusterProbe/Identity.ClusterProbe.csproj -c Release --no-restore --no-self-contained -o /app
FROM dhi.io/aspnetcore:11.0.1-debian13-dev@sha256:2f8ce164fa0e6c1755cc382e1afa0b369f5054fbda5c0703f15b15dcc7d92fc8
USER root
ENV APP_UID=1654
RUN sed -i 's|http://deb.debian.org|https://deb.debian.org|g' /etc/apt/sources.list.d/*.sources && apt-get update \
    && apt-get install --no-install-recommends -y passwd init-system-helpers && groupadd -g "$APP_UID" app && useradd --no-log-init -m -u "$APP_UID" -g app app \
    && apt-get install --no-install-recommends -y libatomic1 libnss3-tools ca-certificates fonts-liberation && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /home/app/.pki/nssdb && chown -R "$APP_UID:$APP_UID" /home/app
WORKDIR /app
COPY --from=build /app ./
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
RUN chmod -R a+rX /app/.playwright && chmod a+rx /app/.playwright/node/linux-x64/node \
    && node_path=/app/.playwright/node/linux-x64/node \
    && "$node_path" /app/.playwright/package/cli.js install --with-deps --only-shell chromium \
    && chmod -R a+rX /ms-playwright && rm -rf /var/lib/apt/lists/*
COPY --chmod=0755 tests/fixtures/Identity.ClusterProbe/run.sh /app/run.sh
ENV HOME=/home/app NODE_EXTRA_CA_CERTS=/certs/ca.crt SSL_CERT_FILE=/certs/ca.crt
USER $APP_UID
RUN /app/.playwright/node/linux-x64/node --version && dotnet /app/Identity.ClusterProbe.dll --browser-smoke
ENTRYPOINT ["/app/run.sh"]
