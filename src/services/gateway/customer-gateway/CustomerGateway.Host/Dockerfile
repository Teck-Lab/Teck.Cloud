# syntax=docker/dockerfile:1
# Build from the repository root. Select --target dev only for local diagnostics.
FROM --platform=$BUILDPLATFORM dhi.io/dotnet:11.0.101-sdk-debian13@sha256:7fb38a0a9cf9a26c6b174afbe0fccef0165b09e4510666844a55e5e83101c17b AS build
WORKDIR /source
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
# Keep locked restore reusable across source edits.
COPY src/shared/SharedKernel.Core/*.csproj src/shared/SharedKernel.Core/packages.lock.json ./src/shared/SharedKernel.Core/
COPY src/shared/SharedKernel.Persistence/*.csproj src/shared/SharedKernel.Persistence/packages.lock.json ./src/shared/SharedKernel.Persistence/
COPY src/shared/SharedKernel.Infrastructure/*.csproj src/shared/SharedKernel.Infrastructure/packages.lock.json ./src/shared/SharedKernel.Infrastructure/
COPY src/shared/Commerce.Contracts/*.csproj src/shared/Commerce.Contracts/packages.lock.json ./src/shared/Commerce.Contracts/
COPY src/services/gateway/Commerce.Gateway/*.csproj src/services/gateway/Commerce.Gateway/packages.lock.json ./src/services/gateway/Commerce.Gateway/
COPY src/services/gateway/customer-gateway/CustomerGateway.Host/*.csproj src/services/gateway/customer-gateway/CustomerGateway.Host/packages.lock.json ./src/services/gateway/customer-gateway/CustomerGateway.Host/
ARG TECK_DELTA_AUDIT=false
RUN dotnet restore src/services/gateway/customer-gateway/CustomerGateway.Host/CustomerGateway.Host.csproj --locked-mode

COPY stylecop.json .editorconfig ./
COPY src/shared ./src/shared
COPY contracts/commerce/grpc ./contracts/commerce/grpc
COPY src/services/gateway/Commerce.Gateway ./src/services/gateway/Commerce.Gateway
COPY src/services/gateway/customer-gateway ./src/services/gateway/customer-gateway
RUN dotnet publish src/services/gateway/customer-gateway/CustomerGateway.Host/CustomerGateway.Host.csproj -c Release --no-restore \
        --no-self-contained -p:UseAppHost=false -o /publish

FROM dhi.io/aspnetcore:11.0.1-debian13-dev@sha256:2f8ce164fa0e6c1755cc382e1afa0b369f5054fbda5c0703f15b15dcc7d92fc8 AS dev
WORKDIR /app
COPY --from=build /publish/ ./
USER 65532:65532
ENTRYPOINT ["dotnet", "CustomerGateway.Host.dll"]

FROM dhi.io/aspnetcore:11.0.1@sha256:766b31fdab06040b8b76296bf7202077c1cd9b9ec9b35f087785fd000fcfb48e AS prod
WORKDIR /app
COPY --from=build /publish/ ./
USER 65532:65532
ENTRYPOINT ["dotnet", "CustomerGateway.Host.dll"]
