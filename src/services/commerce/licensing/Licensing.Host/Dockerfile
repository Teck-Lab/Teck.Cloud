# syntax=docker/dockerfile:1
# Build from the repository root. Select --target dev only for local diagnostics.
FROM --platform=$BUILDPLATFORM dhi.io/dotnet:10.0.405-sdk-debian13@sha256:a4bc11fd0b0045a7fa33e7ba7136d6d1c725dc45850cbd7a78b25ec6bbfee3c3 AS build
WORKDIR /source
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
# Keep locked restore reusable across source edits.
COPY src/shared/SharedKernel.Core/*.csproj src/shared/SharedKernel.Core/packages.lock.json ./src/shared/SharedKernel.Core/
COPY src/shared/SharedKernel.Persistence/*.csproj src/shared/SharedKernel.Persistence/packages.lock.json ./src/shared/SharedKernel.Persistence/
COPY src/shared/SharedKernel.Infrastructure/*.csproj src/shared/SharedKernel.Infrastructure/packages.lock.json ./src/shared/SharedKernel.Infrastructure/
COPY src/shared/Commerce.Contracts/*.csproj src/shared/Commerce.Contracts/packages.lock.json ./src/shared/Commerce.Contracts/
COPY src/services/commerce/licensing/Licensing.Domain/*.csproj src/services/commerce/licensing/Licensing.Domain/packages.lock.json ./src/services/commerce/licensing/Licensing.Domain/
COPY src/services/commerce/licensing/Licensing.Application/*.csproj src/services/commerce/licensing/Licensing.Application/packages.lock.json ./src/services/commerce/licensing/Licensing.Application/
COPY src/services/commerce/licensing/Licensing.Infrastructure/*.csproj src/services/commerce/licensing/Licensing.Infrastructure/packages.lock.json ./src/services/commerce/licensing/Licensing.Infrastructure/
COPY src/services/commerce/licensing/Licensing.Host/*.csproj src/services/commerce/licensing/Licensing.Host/packages.lock.json ./src/services/commerce/licensing/Licensing.Host/
ARG TECK_DELTA_AUDIT=false
RUN --mount=type=cache,target=/root/.nuget/packages \
    --mount=type=cache,target=/root/.local/share/NuGet/v3-cache \
    dotnet restore src/services/commerce/licensing/Licensing.Host/Licensing.Host.csproj --locked-mode

COPY stylecop.json .editorconfig ./
COPY src/shared ./src/shared
COPY contracts/commerce/grpc ./contracts/commerce/grpc
COPY src/services/commerce/licensing ./src/services/commerce/licensing
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish src/services/commerce/licensing/Licensing.Host/Licensing.Host.csproj -c Release --no-restore \
        --no-self-contained -p:UseAppHost=false -o /publish

FROM dhi.io/aspnetcore:10.0.16-debian13-dev@sha256:e74130fe34d9f2d426ac773f41ae1b842264c2eb5024f502396808696bb4198e AS dev
WORKDIR /app
COPY --from=build /publish/ ./
USER 65532:65532
ENTRYPOINT ["dotnet", "Teck.Cloud.Commerce.Licensing.Host.dll"]

FROM dhi.io/aspnetcore:10.0.16@sha256:e6e78047cc75887e73e2bf5f46be890244da32f93fff9c5f6bb2afe459f49fd0 AS prod
WORKDIR /app
COPY --from=build /publish/ ./
USER 65532:65532
ENTRYPOINT ["dotnet", "Teck.Cloud.Commerce.Licensing.Host.dll"]
