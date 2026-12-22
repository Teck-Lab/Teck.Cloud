# syntax=docker/dockerfile:1
FROM dhi.io/dotnet:10.0.405-sdk-debian13@sha256:a4bc11fd0b0045a7fa33e7ba7136d6d1c725dc45850cbd7a78b25ec6bbfee3c3 AS build
WORKDIR /source
ARG TECK_DELTA_AUDIT=false
COPY global.json nuget.config Directory.Build.props Directory.Packages.props stylecop.json .editorconfig ./
COPY tests/fixtures/Identity.ClusterProbe ./tests/fixtures/Identity.ClusterProbe
COPY tests/e2e/web/Identity.E2ETests/IdentityProvisioner.cs ./tests/e2e/web/Identity.E2ETests/IdentityProvisioner.cs
COPY tests/fixtures/Identity.TestHost/Assets/index.html ./tests/fixtures/Identity.TestHost/Assets/index.html
RUN dotnet restore tests/fixtures/Identity.ClusterProbe/Identity.ClusterProbe.csproj --locked-mode
RUN dotnet publish tests/fixtures/Identity.ClusterProbe/Identity.ClusterProbe.csproj -c Release --no-restore --no-self-contained -o /app
FROM dhi.io/aspnetcore:10.0.16-debian13-dev@sha256:e74130fe34d9f2d426ac773f41ae1b842264c2eb5024f502396808696bb4198e
USER root
ENV APP_UID=1654
RUN apt-get update && apt-get install --no-install-recommends -y passwd init-system-helpers && groupadd -g "$APP_UID" app && useradd --no-log-init -m -u "$APP_UID" -g app app \
    && apt-get install --no-install-recommends -y libnss3-tools ca-certificates fonts-liberation && rm -rf /var/lib/apt/lists/* \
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
