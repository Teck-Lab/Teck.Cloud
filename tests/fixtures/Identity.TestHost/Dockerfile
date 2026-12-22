# syntax=docker/dockerfile:1
FROM dhi.io/dotnet:10.0.405-sdk-debian13@sha256:a4bc11fd0b0045a7fa33e7ba7136d6d1c725dc45850cbd7a78b25ec6bbfee3c3 AS build
WORKDIR /source
ARG TECK_DELTA_AUDIT=false
COPY global.json nuget.config Directory.Build.props Directory.Packages.props stylecop.json .editorconfig ./
COPY src/shared ./src/shared
COPY tests/fixtures/Identity.TestHost ./tests/fixtures/Identity.TestHost
RUN dotnet restore tests/fixtures/Identity.TestHost/Identity.TestHost.csproj --locked-mode
RUN dotnet publish tests/fixtures/Identity.TestHost/Identity.TestHost.csproj -c Release --no-restore --no-self-contained -o /app
FROM dhi.io/aspnetcore:10.0.16@sha256:e6e78047cc75887e73e2bf5f46be890244da32f93fff9c5f6bb2afe459f49fd0
WORKDIR /app
COPY --from=build /app ./
USER 65532:65532
EXPOSE 8080
ENTRYPOINT ["dotnet", "Identity.TestHost.dll"]
