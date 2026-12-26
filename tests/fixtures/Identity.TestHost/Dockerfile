# syntax=docker/dockerfile:1
FROM dhi.io/dotnet:11.0.101-sdk-debian13@sha256:7fb38a0a9cf9a26c6b174afbe0fccef0165b09e4510666844a55e5e83101c17b AS build
WORKDIR /source
ARG TECK_DELTA_AUDIT=false
COPY global.json nuget.config Directory.Build.props Directory.Packages.props stylecop.json .editorconfig ./
COPY src/shared ./src/shared
COPY tests/fixtures/Identity.TestHost ./tests/fixtures/Identity.TestHost
RUN dotnet restore tests/fixtures/Identity.TestHost/Identity.TestHost.csproj --locked-mode
RUN dotnet publish tests/fixtures/Identity.TestHost/Identity.TestHost.csproj -c Release --no-restore --no-self-contained -o /app
FROM dhi.io/aspnetcore:11.0.1@sha256:766b31fdab06040b8b76296bf7202077c1cd9b9ec9b35f087785fd000fcfb48e
WORKDIR /app
COPY --from=build /app ./
USER 65532:65532
EXPOSE 8080
ENTRYPOINT ["dotnet", "Identity.TestHost.dll"]
