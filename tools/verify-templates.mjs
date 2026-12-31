import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { serviceImages } from "./build-service-image.mjs";
import { addServiceProjects, instantiate } from "./generate-service.mjs";
import { validateServiceLayout } from "./verify-service-layout.mjs";

const root = fs.mkdtempSync(path.join(os.tmpdir(), "teck-gen-"));
const repo = path.resolve(import.meta.dirname, "..");
const dotnet = (...args) => execFileSync("dotnet", args, { cwd: root, stdio: "inherit" });
try {
  for (const entry of [
    "Directory.Build.props",
    "Directory.Packages.props",
    ".editorconfig",
    "stylecop.json",
    "global.json",
    "nuget.config",
    "src/shared/SharedKernel.Core",
    "src/shared/SharedKernel.Infrastructure",
    "src/shared/SharedKernel.Persistence",
    "tests/architecture/Teck.Cloud.ArchitectureRules",
  ]) {
    fs.cpSync(path.join(repo, entry), path.join(root, entry), {
      recursive: true,
      filter: (f) => !["obj", "bin", "TestResults"].includes(path.basename(f)),
    });
  }
  fs.mkdirSync(path.join(root, "src/services"), { recursive: true });
  const args = ["service", "--name", "Inventory", "--domain", "warehouse"];
  const { suites, host } = instantiate(args, root);
  const image = serviceImages(root).get("Inventory.Host");
  assert.equal(image?.image, "localhost/teck/inventory:local");
  const dockerfile = fs.readFileSync(path.join(root, image.dockerfile), "utf8");
  assert.ok(dockerfile.includes(`dotnet restore ${host}/Inventory.Host.csproj --locked-mode`));
  assert.ok(dockerfile.trimEnd().endsWith('ENTRYPOINT ["dotnet", "Inventory.Host.dll"]'));
  const project = JSON.parse(fs.readFileSync(path.join(root, host, "project.json"), "utf8"));
  assert.equal(
    project.targets["container:build"].options.command,
    "node tools/build-service-image.mjs Inventory.Host",
  );
  assert.ok(
    fs
      .readFileSync(path.join(root, host, "Dockerfile.dockerignore"), "utf8")
      .includes("!src/services/warehouse/inventory/**"),
  );
  assert.throws(() => instantiate(args, root), /already exists/);
  fs.writeFileSync(path.join(root, "Teck.Cloud.slnx"), "<Solution />\n");
  const projects = addServiceProjects(root, host, suites);
  const solution = fs.readFileSync(path.join(root, "Teck.Cloud.slnx"), "utf8");
  assert.equal(solution.match(/<Project Path=/g)?.length, 7);
  // Only the disposable solution and code generator may create their initial locks.
  dotnet("restore", "Teck.Cloud.slnx", "-p:RestoreLockedMode=false");
  dotnet("build", "Teck.Cloud.slnx", "--no-restore");
  const owner = ["--service", "Inventory", "--capability", "Products"];
  const create = [
    "endpoint",
    "--name",
    "CreateProduct",
    ...owner,
    "--method",
    "POST",
    "--resource",
    "products",
    "--scope",
    "create",
  ];
  instantiate(create, root);
  assert.throws(() => instantiate(create, root), /Refusing existing directory/);
  instantiate(
    [
      "endpoint",
      "--name",
      "GetProduct",
      ...owner,
      "--method",
      "GET",
      "--resource",
      "products",
      "--scope",
      "read",
    ],
    root,
  );
  for (const [name, method, scope] of [
    ["ReplaceProduct", "PUT", "replace"],
    ["PatchProduct", "PATCH", "update"],
    ["DeleteProduct", "DELETE", "delete"],
  ]) {
    instantiate(
      [
        "endpoint",
        "--name",
        name,
        ...owner,
        "--method",
        method,
        "--resource",
        "products",
        "--scope",
        scope,
      ],
      root,
    );
  }
  instantiate(["command", "--name", "ArchiveProduct", ...owner], root);
  instantiate(["query", "--name", "FindProduct", ...owner], root);
  assert.deepEqual(validateServiceLayout(root), []);
  const read = (file) => fs.readFileSync(path.join(root, host, file), "utf8");
  assert.match(
    read("Http/CreateProduct/Endpoint.cs"),
    /RequireProtectedResource\("products", "create"\)/,
  );
  assert.match(read("Http/GetProduct/Mapper.cs"), /GetProductQuery/);
  // Generate without a live broker, database, Keycloak installation or production secrets.
  execFileSync(
    "dotnet",
    [
      "run",
      "--project",
      host,
      "-p:GenerateHandlers=true",
      "-p:RestoreLockedMode=false",
      "--",
      "codegen",
      "write",
    ],
    {
      cwd: root,
      stdio: "inherit",
      env: {
        ...process.env,
        ConnectionStrings__InventoryWrite: "Host=localhost;Database=inventory",
        ConnectionStrings__redis: "localhost,serviceName=primary",
        ConnectionStrings__rabbitmq: "amqp://localhost",
        Identity__ServerUrl: "https://identity.invalid/",
        Identity__Realm: "fixture",
        Identity__Audience: "inventory",
        Identity__TenantReaderSecret: "fixture",
      },
    },
  );
  for (const [feature, type] of [
    ["CreateProduct", "Command"],
    ["GetProduct", "Query"],
    ["ReplaceProduct", "Command"],
    ["PatchProduct", "Command"],
    ["DeleteProduct", "Command"],
    ["ArchiveProduct", "Command"],
    ["FindProduct", "Query"],
  ]) {
    const messageType = `${feature}${type}`;
    const applicationValidator = path.join(
      root,
      "src/services/warehouse/inventory/Inventory.Application/Products/Features",
      feature,
      "V1",
      `${messageType}Validator.cs`,
    );
    assert.ok(fs.existsSync(applicationValidator), messageType);
    const hostValidator = path.join(root, host, "Http", feature, "Validator.cs");
    assert.ok(!fs.existsSync(hostValidator), messageType);
  }
  const integrationSuite = suites.find((suite) => suite.endsWith(".IntegrationTests"));
  assert.ok(integrationSuite, "Expected a generated IntegrationTests suite.");
  fs.writeFileSync(
    path.join(root, integrationSuite, "GeneratedStaticDispatchTests.cs"),
    generatedStaticDispatchTestSource().replaceAll("{{serviceDir}}", "inventory"),
  );
  dotnet("restore", "Teck.Cloud.slnx", "--locked-mode");
  dotnet("build", "Teck.Cloud.slnx", "--no-restore", "-c", "Release");
  for (const project of projects)
    dotnet(
      "test",
      "--project",
      project,
      "--no-build",
      "-c",
      "Release",
      "--",
      "--minimum-expected-tests",
      "1",
    );
} finally {
  fs.rmSync(root, { recursive: true, force: true, maxRetries: 3 });
}

function generatedStaticDispatchTestSource() {
  return `using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using ErrorOr;
using FluentValidation;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Messaging;
using Shouldly;
using Teck.Cloud.Warehouse.Inventory.Application.Items;
using Teck.Cloud.Warehouse.Inventory.Application.Items.ReadModels;
using Teck.Cloud.Warehouse.Inventory.Application.Products.Features.FindProduct.V1;
using Teck.Cloud.Warehouse.Inventory.Host;
using Teck.Cloud.Warehouse.Inventory.Infrastructure.Database;
using Teck.Cloud.Warehouse.Inventory.Infrastructure.Items;
using Wolverine;
using Xunit;

namespace Inventory.IntegrationTests;

/// <summary>Exercises the generated static handler and endpoint path rather than generated field names.</summary>
public sealed class GeneratedStaticDispatchTests
{
    private const string TestScheme = "Test";

    private static readonly string[] HostArguments =
    [
        "--urls=http://127.0.0.1:0",
        "--ConnectionStrings:InventoryWrite=Host=127.0.0.1;Port=1;Database=unused",
        "--ConnectionStrings:InventoryRead=Host=127.0.0.1;Port=1;Database=unused",
        "--ConnectionStrings:rabbitmq=amqp://guest:guest@127.0.0.1:1/",
        "--ConnectionStrings:redis=127.0.0.1:1,serviceName=primary",
        "--Identity:ServerUrl=https://identity.invalid/",
        "--Identity:Realm=fixture",
        "--Identity:Audience=inventory",
        "--Identity:TenantReaderSecret=fixture",
    ];

    /// <summary>Generated endpoints expose all five verbs and translate invalid validation while admitting a valid static query.</summary>
    /// <returns>The generated endpoint assertion task.</returns>
    [Fact]
    public async Task GeneratedEndpointsMapFiveVerbsAndDispatchInvalidAndValidStaticMessages()
    {
        var ct = TestContext.Current.CancellationToken;
        GeneratedHandlerRegistry.Require(typeof(InventoryHost).Assembly, "Generated template registry invalid:");
        await using var app = InventoryHost.Build(
            HostArguments,
            ConfigureHttpCompositionServices,
            ConfigureHttpCompositionWolverine);
        await app.StartAsync(ct).ConfigureAwait(true);
        try
        {
            AssertGeneratedVerbMappings(app);
            var policy = app.Services.GetRequiredService<InventoryItemPolicy>();
            app.Services.GetRequiredService<InventoryItemPolicy>().ShouldBeSameAs(policy);
            await using (var scopeOne = app.Services.CreateAsyncScope())
            await using (var scopeTwo = app.Services.CreateAsyncScope())
            {
                var storeOne = scopeOne.ServiceProvider.GetRequiredService<InventoryItemStore>();
                storeOne.ShouldBeSameAs(scopeOne.ServiceProvider.GetRequiredService<InventoryItemStore>());
                storeOne.ShouldNotBeSameAs(scopeTwo.ServiceProvider.GetRequiredService<InventoryItemStore>());
            }

            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address, UriKind.Absolute) };
            var invalid = await client.GetAsync("/v1/{{serviceDir}}/getproduct/" + Guid.Empty.ToString("D"), ct).ConfigureAwait(true);
            var invalidBody = await invalid.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest, invalidBody);
            using (var problem = JsonDocument.Parse(invalidBody))
            {
                problem.RootElement.GetProperty("code").GetString().ShouldBe("invalid_request");
                problem.RootElement.GetProperty("errors")[0].GetProperty("name").GetString().ShouldBe("id");
            }

            var valid = await client.GetAsync("/v1/{{serviceDir}}/getproduct/" + Guid.NewGuid().ToString("D"), ct).ConfigureAwait(true);
            var validBody = await valid.Content.ReadAsStringAsync(ct).ConfigureAwait(true);
            valid.StatusCode.ShouldBe(HttpStatusCode.InternalServerError, validBody);
            using (var problem = JsonDocument.Parse(validBody))
            {
                problem.RootElement.GetProperty("status").GetInt32().ShouldBe(500);
                problem.RootElement.GetProperty("title").GetString().ShouldBe("An unexpected error occurred.");
                problem.RootElement.TryGetProperty("code", out _).ShouldBeFalse();
            }
        }
        finally
        {
            await app.StopAsync(ct).ConfigureAwait(true);
        }
    }

    /// <summary>A generated static query rejects invalid input before dispatch and reaches the handler for a valid value.</summary>
    /// <returns>The generated static-bus assertion task.</returns>
    [Fact]
    public async Task GeneratedStaticBusRejectsInvalidAndAdmitsValidQueries()
    {
        var ct = TestContext.Current.CancellationToken;
        GeneratedHandlerRegistry.Require(typeof(InventoryHost).Assembly, "Generated template registry invalid:");
        var builder = global::Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        ConfigureServices(builder.Services);
        _ = builder.UseWolverine(ConfigureWolverineOptions);
        using var host = builder.Build();
        await host.StartAsync(ct).ConfigureAwait(true);
        try
        {
            var bus = host.MessageBus();
            const string tenant = "tenant-a";
            var failure = await Should.ThrowAsync<ValidationException>(() => bus.InvokeForTenantAsync<ErrorOr<Guid>>(
                tenant,
                new FindProductQuery(tenant, Guid.Empty),
                ct)).ConfigureAwait(true);
            failure.Errors.ShouldContain(error => string.Equals(error.PropertyName, "Id", StringComparison.OrdinalIgnoreCase));

            var valid = await bus.InvokeForTenantAsync<ErrorOr<Guid>>(tenant, new FindProductQuery(tenant, Guid.NewGuid()), ct).ConfigureAwait(true);
            valid.IsError.ShouldBeTrue();
            valid.FirstError.Code.ShouldBe("FindProduct.Unimplemented");
        }
        finally
        {
            await host.StopAsync(ct).ConfigureAwait(true);
        }
    }

    private static void AssertGeneratedVerbMappings(IEndpointRouteBuilder app)
    {
        var routes = app.DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => (
                Methods: endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [],
                Pattern: endpoint.RoutePattern.RawText ?? string.Empty))
            .ToArray();
        foreach (var (method, segment) in new[]
        {
            ("POST", "createproduct"),
            ("GET", "getproduct"),
            ("PUT", "replaceproduct"),
            ("PATCH", "patchproduct"),
            ("DELETE", "deleteproduct"),
        })
        {
            routes.ShouldContain(
                route => route.Methods.Contains(method, StringComparer.Ordinal)
                    && route.Pattern.Contains("/{{serviceDir}}/" + segment, StringComparison.Ordinal),
                method + " mapping for " + segment + " must exist");
        }
    }

    private static void ConfigureHttpCompositionServices(IServiceCollection services)
    {
        _ = services.RemoveAll<ITenantDirectory>();
        _ = services.AddScoped<ITenantDirectory, ActiveTenantDirectory>();
        _ = services.RemoveAll<IAuthorizationPolicyProvider>();
        _ = services.AddSingleton<IAuthorizationPolicyProvider, AllowAllPolicyProvider>();
        _ = services.AddAuthentication(TestScheme).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestScheme, static _ => { });
        _ = services.PostConfigure<AuthenticationOptions>(static options =>
        {
            options.DefaultScheme = TestScheme;
            options.DefaultAuthenticateScheme = TestScheme;
            options.DefaultChallengeScheme = TestScheme;
            options.DefaultForbidScheme = TestScheme;
        });
    }

    private static void ConfigureHttpCompositionWolverine(WolverineOptions options)
    {
        options.Durability.Mode = DurabilityMode.MediatorOnly;
        options.DisableAllExternalListeners = true;
        options.ResourceMigrationFailureMode = ResourceMigrationFailureMode.ContinueOnFailures;
        options.StubAllExternalTransports();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        _ = services.AddRouting();
        _ = services.AddProblemDetails();
        _ = services.AddAuthorization();
        _ = services.AddSingleton<IAuthorizationPolicyProvider, AllowAllPolicyProvider>();
        _ = services.AddScoped<OperationContext>();
        _ = services.AddScoped<ITenantDirectory, ActiveTenantDirectory>();
        _ = services.AddDbContext<InventoryReadDbContext>(options => options.UseNpgsql("Host=127.0.0.1;Port=1;Database=unused"));
    }

    private static void ConfigureWolverineOptions(WolverineOptions options)
    {
        options.ApplicationAssembly = typeof(InventoryHost).Assembly;
        options.ServiceName = "Inventory.TemplateTest";
        options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
        _ = options.Discovery.IncludeAssembly(typeof(InventoryItemReadModel).Assembly);
        _ = options.UseFoundationValidation();
        options.Policies.AddMiddleware(typeof(TenantMessageMiddleware), chain => typeof(ITenantMessage).IsAssignableFrom(chain.MessageType));
        options.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
        options.CodeGeneration.SourceCodeWritingEnabled = false;
        _ = options.Services.Configure<JasperFxOptions>(settings =>
        {
            ConfigureProfile(settings.Development);
            ConfigureProfile(settings.Production);
        });
    }

    private static void ConfigureProfile(Profile profile)
    {
        profile.GeneratedCodeMode = TypeLoadMode.Static;
        profile.SourceCodeWritingEnabled = false;
        profile.AssertAllPreGeneratedTypesExist = true;
    }

    private sealed class ActiveTenantDirectory : ITenantDirectory
    {
        public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [
                    new Claim("sub", "fixture-subject"),
                    new Claim("organization", "11111111-1111-1111-1111-111111111111"),
                ],
                Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class AllowAllPolicyProvider : IAuthorizationPolicyProvider
    {
        private static readonly AuthorizationPolicy AllowAllPolicy =
            new AuthorizationPolicyBuilder().RequireAssertion(_ => true).Build();

        public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => Task.FromResult(AllowAllPolicy);

        public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => Task.FromResult<AuthorizationPolicy?>(null);

        public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
        {
            _ = policyName;
            return Task.FromResult<AuthorizationPolicy?>(AllowAllPolicy);
        }
    }
}
`;
}
