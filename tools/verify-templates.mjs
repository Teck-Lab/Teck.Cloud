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
  const registry = read("Internal/Generated/WolverineHandlers/GeneratedHandlerRegistry.cs");
  const handlerDirectory = path.join(root, host, "Internal/Generated/WolverineHandlers");
  const generatedHandlers = fs
    .readdirSync(handlerDirectory)
    .filter((file) => file.endsWith(".cs"))
    .map((file) => fs.readFileSync(path.join(handlerDirectory, file), "utf8"))
    .join("\n");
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
    assert.ok(registry.includes(`${messageType}Handler`), messageType);
    assert.ok(generatedHandlers.includes(`_validatorOf${messageType}`), messageType);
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
