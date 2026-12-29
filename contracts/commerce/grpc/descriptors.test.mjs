import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";

const repoRoot = path.resolve(import.meta.dirname, "../../..");
const contractRoot = path.join(repoRoot, "contracts/commerce");
test("the schema harness compiles all four files without generating services", () => {
  const grpc = path.join(contractRoot, "grpc/v1");
  // Schema-only harness project.
  const projectPath = path.join(grpc, "Commerce.Contract.Protos.csproj");
  const project = fs.readFileSync(projectPath, "utf8");
  assert.match(project, /<PackageReference Include="Grpc\.Tools" PrivateAssets="all" \/>/);
  assert.match(project, /<PackageReference Include="Google\.Protobuf" \/>/);
  assert.doesNotMatch(
    project,
    /<ProjectReference/,
    "schema harness has no runtime project references",
  );
  for (const proto of ["orders.proto", "licensing.proto"])
    assert.match(
      project,
      new RegExp(`<Protobuf Include="${proto}" GrpcServices="None" />`),
      `${proto} compiles without server/client generation`,
    );
  const protobufEntries = [...project.matchAll(/<Protobuf\b([^>]*)\/>/g)].map((match) => match[1]);
  for (const proto of ["../v2/orders.proto", "../v2/licensing.proto"]) {
    const attributes = protobufEntries.find(
      (entry) => entry.match(/\bInclude="([^"]+)"/)?.[1] === proto,
    );
    assert.ok(attributes, `contract harness compiles ${proto}`);
    assert.match(
      attributes,
      /\bGrpcServices="None"/,
      `${proto} compiles without server/client generation`,
    );
  }
  assert.ok(
    fs.existsSync(path.join(grpc, "packages.lock.json")),
    "protobuf harness has a checked-in package lock",
  );
});

test("published protos keep their frozen packages and RPC inventory", () => {
  const v1 = path.join(contractRoot, "grpc/v1");
  const v2 = path.join(contractRoot, "grpc/v2");
  const ordersV1 = fs.readFileSync(path.join(v1, "orders.proto"), "utf8");
  const licensingV1 = fs.readFileSync(path.join(v1, "licensing.proto"), "utf8");
  const ordersV2 = fs.readFileSync(path.join(v2, "orders.proto"), "utf8");
  const licensingV2 = fs.readFileSync(path.join(v2, "licensing.proto"), "utf8");
  assert.match(ordersV1, /^package teck\.cloud\.commerce\.orders\.v1;$/mu);
  assert.match(licensingV1, /^package teck\.cloud\.commerce\.licensing\.v1;$/mu);
  assert.equal(
    [...ordersV1.matchAll(/^\s*rpc\s+(\w+)/gmu)].length,
    11,
    "v1 Orders RPC baseline stays unchanged",
  );
  assert.equal(
    [...licensingV1.matchAll(/^\s*rpc\s+(\w+)/gmu)].length,
    2,
    "v1 Licensing RPC baseline stays unchanged",
  );
  assert.deepEqual(
    [...ordersV2.matchAll(/^\s*rpc\s+(\w+)/gmu)].map((match) => match[1]),
    ["CheckCurrentEntitlement"],
    "v2 Orders exposes exactly its retained entitlement RPC",
  );
  assert.deepEqual(
    [...licensingV2.matchAll(/^\s*rpc\s+(\w+)/gmu)].map((match) => match[1]),
    ["GetCurrentLicense", "VerifyLicense"],
    "v2 Licensing exposes exactly its retained two RPCs",
  );
});

const DESCRIPTOR_READER_SOURCE = `using System.Reflection;
using System.Text.Json;
using Google.Protobuf.Reflection;

internal static class Program
{
    private static readonly string[] TypeNames =
    [
        "Teck.Cloud.Commerce.Orders.V1.GetCatalogRequest",
        "Teck.Cloud.Commerce.Licensing.V1.GetCurrentLicenseRequest",
        "Teck.Cloud.Commerce.Orders.V2.CheckCurrentEntitlementRequest",
        "Teck.Cloud.Commerce.Licensing.V2.GetCurrentLicenseRequest",
    ];

    private static void Main(string[] args)
    {
        var assemblyPath = args.Length > 0
            ? args[0]
            : Path.Combine(AppContext.BaseDirectory, "Commerce.Contract.Protos.dll");
        var assembly = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        var reports = new List<object>();
        foreach (var typeName in TypeNames)
        {
            var type = assembly.GetType(typeName, throwOnError: false);
            var descriptor = type
                ?.GetProperty("Descriptor", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null) as MessageDescriptor;
            if (descriptor is null)
            {
                reports.Add(new { typeName, missing = true });
                continue;
            }

            reports.Add(new { typeName, missing = false, file = DescribeFile(descriptor.File) });
        }

        Console.WriteLine(JsonSerializer.Serialize(reports));
    }

    private static object DescribeFile(FileDescriptor file) => new
    {
        package = file.Package,
        services = file.Services.Select(service => new
        {
            fullName = service.FullName,
            methods = service.Methods.Select(method => new
            {
                name = method.Name,
                inputType = "." + method.InputType.FullName,
                outputType = "." + method.OutputType.FullName,
                clientStreaming = method.IsClientStreaming,
                serverStreaming = method.IsServerStreaming,
            }).ToArray(),
        }).ToArray(),
        messages = AllMessages(file.MessageTypes).Select(message => new
        {
            name = message.Name,
            fullName = message.FullName,
            fields = message.Fields.InDeclarationOrder().Select(DescribeField).ToArray(),
        }).ToArray(),
        enums = AllEnums(file.EnumTypes, file.MessageTypes).Select(descriptor => new
        {
            name = descriptor.Name,
            fullName = descriptor.FullName,
            values = descriptor.Values.Select(value => new
            {
                name = value.Name,
                number = value.Number,
            }).ToArray(),
        }).ToArray(),
    };

    private static IEnumerable<MessageDescriptor> AllMessages(IEnumerable<MessageDescriptor> messages)
    {
        foreach (var message in messages)
        {
            yield return message;
            foreach (var nested in AllMessages(message.NestedTypes))
                yield return nested;
        }
    }

    private static IEnumerable<EnumDescriptor> AllEnums(
        IEnumerable<EnumDescriptor> enums,
        IEnumerable<MessageDescriptor> messages)
    {
        foreach (var descriptor in enums)
            yield return descriptor;
        foreach (var message in messages)
            foreach (var descriptor in AllEnums(message.EnumTypes, message.NestedTypes))
                yield return descriptor;
    }

    private static object DescribeField(FieldDescriptor field) => new
    {
        name = field.Name,
        number = field.FieldNumber,
        type = field.FieldType.ToString(),
        typeName = field.FieldType == FieldType.Message
            ? "." + field.MessageType.FullName
            : field.FieldType == FieldType.Enum
                ? "." + field.EnumType.FullName
                : null,
        repeated = field.IsRepeated,
        optional = field.ContainingOneof is { IsSynthetic: true },
        presence = field.HasPresence,
    };
}`;

function pinnedPackageVersion(packageName) {
  const props = fs.readFileSync(path.join(repoRoot, "Directory.Packages.props"), "utf8");
  const version = props.match(
    new RegExp(`<PackageVersion Include="${RegExp.escape(packageName)}" Version="([^"]+)" />`, "u"),
  )?.[1];
  assert.ok(version, `${packageName} must be pinned in Directory.Packages.props`);
  return version;
}

test("Orders uses the centrally pinned FastEndpoints generator for its build and CLI", () => {
  const host = path.join(repoRoot, "src/services/commerce/orders/Orders.Host");
  const project = fs.readFileSync(path.join(host, "Orders.Host.csproj"), "utf8");
  const manifest = JSON.parse(fs.readFileSync(path.join(host, "dotnet-tools.json"), "utf8"));
  const version = pinnedPackageVersion("FastEndpoints.Generator");
  assert.equal(project.match(/<GeneratorCliVersion>([^<]+)<\/GeneratorCliVersion>/u)?.[1], version);
  assert.equal(manifest.tools["fastendpoints.generator.cli"].version, version);
});

// Resolve the Google.Protobuf assembly the producer actually restored. The
// locked producer build writes obj/project.assets.json next to the harness
// project; its packageFolders and net11.0 target decide the package location
// and asset, so a configured package folder or another compatible TFM is
// honoured without guessing the NuGet cache and without restoring or
// rebuilding the producer.
const COMPATIBLE_PROTOBUF_ASSETS = [
  /^lib\/net11\.0\//u,
  /^lib\/net10\.0\//u,
  /^lib\/net9\.0\//u,
  /^lib\/net8\.0\//u,
  /^lib\/net7\.0\//u,
  /^lib\/net6\.0\//u,
  /^lib\/net5\.0\//u,
  /^lib\/netcoreapp3\.1\//u,
  /^lib\/netstandard2\.1\//u,
  /^lib\/netstandard2\.0\//u,
];

function googleProtobufAssembly(projectPath) {
  const protobufVersion = pinnedPackageVersion("Google.Protobuf");
  const assetsFile = path.join(path.dirname(projectPath), "obj", "project.assets.json");
  assert.ok(
    fs.existsSync(assetsFile),
    `Google.Protobuf ${protobufVersion} must be resolved from the producer's ${assetsFile}; run the locked producer build first so its restore records the package folder and asset, and never restore or rebuild the producer to inspect descriptors`,
  );
  const assets = JSON.parse(fs.readFileSync(assetsFile, "utf8"));
  const packageKey = `Google.Protobuf/${protobufVersion}`;
  const assetPaths = new Set();
  for (const [targetName, target] of Object.entries(assets.targets ?? {})) {
    if (targetName !== "net11.0" && !targetName.startsWith("net11.0/")) continue;
    const entry = Object.entries(target ?? {}).find(
      ([key]) => key.toLowerCase() === packageKey.toLowerCase(),
    )?.[1];
    if (!entry) continue;
    for (const asset of [...Object.keys(entry.compile ?? {}), ...Object.keys(entry.runtime ?? {})])
      if (asset.endsWith(".dll")) assetPaths.add(asset);
  }
  assert.ok(
    assetPaths.size > 0,
    `${assetsFile} must record a net11.0 compile or runtime asset for Google.Protobuf ${protobufVersion}; found targets ${JSON.stringify(Object.keys(assets.targets ?? {}))}`,
  );
  const preferred = [...assetPaths]
    .map((asset) => ({
      asset,
      rank: COMPATIBLE_PROTOBUF_ASSETS.findIndex((pattern) =>
        pattern.test(asset.replaceAll("\\", "/")),
      ),
    }))
    .filter(({ rank }) => rank >= 0)
    .sort((left, right) => left.rank - right.rank);
  assert.ok(
    preferred.length > 0,
    `${assetsFile} must record a net11.0-compatible asset for Google.Protobuf ${protobufVersion}; found ${JSON.stringify([...assetPaths])}`,
  );
  const packageFolders = Object.keys(assets.packageFolders ?? {});
  assert.ok(
    packageFolders.length > 0,
    `${assetsFile} must declare at least one package folder for Google.Protobuf ${protobufVersion}`,
  );
  const candidates = packageFolders.flatMap((folder) =>
    preferred.map(({ asset }) => path.resolve(folder, "google.protobuf", protobufVersion, asset)),
  );
  const assembly = candidates.find((candidate) => fs.existsSync(candidate));
  assert.ok(
    assembly,
    `Google.Protobuf ${protobufVersion} must resolve to an existing assembly from the package folders in ${assetsFile}; tried ${JSON.stringify(candidates)}; the descriptor reader references the restored asset directly and never restores or rebuilds packages`,
  );
  return assembly;
}

function xmlText(value) {
  return value
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

// The reader references the exact producer assembly and the restored
// Google.Protobuf assembly directly. A ProjectReference or PackageReference
// would let the reader build restore or rebuild the producer, so the reader
// carries neither and its restore needs no packages.
function writeDescriptorReader(parent, harnessAssembly, protobufAssembly) {
  const readerDirectory = path.join(parent, "descriptor-reader");
  fs.mkdirSync(readerDirectory, { recursive: true });
  // The reader is independent of the producer harness: its own global.json
  // selects the pinned SDK, and an empty Directory.Build.props stops the
  // inherited-search above the scratch tree so repository analyzers and
  // package references never enter this package-free build.
  const globalJson = path.join(repoRoot, "global.json");
  fs.copyFileSync(globalJson, path.join(readerDirectory, "global.json"));
  assert.deepEqual(
    fs.readFileSync(path.join(readerDirectory, "global.json")),
    fs.readFileSync(globalJson),
    "the descriptor reader copies the repository global.json byte-for-byte",
  );
  fs.writeFileSync(path.join(readerDirectory, "Directory.Build.props"), "<Project />\n");
  const harnessPath = path.resolve(harnessAssembly);
  const protobufPath = path.resolve(protobufAssembly);
  fs.writeFileSync(
    path.join(readerDirectory, "reader.csproj"),
    `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>CommerceDescriptorReader</AssemblyName>
    <NuGetAudit>false</NuGetAudit>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Commerce.Contract.Protos">
      <HintPath>${xmlText(harnessPath)}</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Google.Protobuf">
      <HintPath>${xmlText(protobufPath)}</HintPath>
    </Reference>
  </ItemGroup>
</Project>
`,
  );
  fs.writeFileSync(path.join(readerDirectory, "Program.cs"), DESCRIPTOR_READER_SOURCE);
  const generated = fs.readFileSync(path.join(readerDirectory, "reader.csproj"), "utf8");
  assert.doesNotMatch(
    generated,
    /<(?:ProjectReference|PackageReference)\b/u,
    "the descriptor reader must reference assemblies directly, never the producer project or a package",
  );
  assert.match(
    generated,
    /<Reference Include="Commerce\.Contract\.Protos">[\s\S]*<HintPath>[^<]*Commerce\.Contract\.Protos\.dll<\/HintPath>[\s\S]*<Private>false<\/Private>/u,
    "the descriptor reader references the exact producer assembly and never copies it",
  );
  return readerDirectory;
}

function buildProtobufContract(projectPath, { rebuild = true } = {}) {
  const version = spawnSync("dotnet", ["--version"], {
    cwd: path.dirname(projectPath),
    encoding: "utf8",
    timeout: 60_000,
  });
  assert.equal(
    version.error,
    undefined,
    "dotnet SDK is required to compile the contract protos; install the global.json SDK",
  );
  assert.equal(version.status, 0, version.stderr);
  assert.ok(
    fs.existsSync(path.join(path.dirname(projectPath), "packages.lock.json")),
    "the protobuf harness must keep a checked-in package lock",
  );
  const build = spawnSync(
    "dotnet",
    [
      "build",
      projectPath,
      "-p:RestoreLockedMode=true",
      ...(rebuild ? ["-t:Rebuild"] : []),
      "-nologo",
      "-v",
      "minimal",
    ],
    {
      cwd: path.dirname(projectPath),
      encoding: "utf8",
      timeout: 600_000,
      maxBuffer: 32 * 1024 * 1024,
      env: { ...process.env, DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "1" },
    },
  );
  assert.equal(build.status, 0, `protobuf compilation failed\n${build.stdout}${build.stderr}`);
}

function readCompiledDescriptors(readerDirectory, harnessAssembly) {
  const build = spawnSync(
    "dotnet",
    [
      "build",
      path.join(readerDirectory, "reader.csproj"),
      "-nologo",
      "-v",
      "minimal",
      "-p:NuGetAudit=false",
      "-p:RestoreIgnoreFailedSources=true",
    ],
    {
      cwd: readerDirectory,
      encoding: "utf8",
      timeout: 600_000,
      maxBuffer: 32 * 1024 * 1024,
      env: { ...process.env, DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "1" },
    },
  );
  assert.equal(
    build.error,
    undefined,
    "dotnet SDK is required to read the compiled protobuf descriptors",
  );
  assert.equal(build.status, 0, `descriptor reader build failed\n${build.stdout}${build.stderr}`);
  const readerAssembly = path.join(
    readerDirectory,
    "bin",
    "Debug",
    "net11.0",
    "CommerceDescriptorReader.dll",
  );
  assert.ok(fs.existsSync(readerAssembly), "descriptor reader assembly exists after its build");
  assert.ok(
    fs.existsSync(harnessAssembly),
    `compiled harness assembly exists at ${harnessAssembly}`,
  );
  const run = spawnSync("dotnet", [readerAssembly, harnessAssembly], {
    cwd: readerDirectory,
    encoding: "utf8",
    timeout: 120_000,
    maxBuffer: 32 * 1024 * 1024,
    env: { ...process.env, DOTNET_NOLOGO: "true", DOTNET_CLI_TELEMETRY_OPTOUT: "1" },
  });
  assert.equal(run.status, 0, `descriptor reader failed\n${run.stdout}${run.stderr}`);
  const line = run.stdout.trim().split(/\r?\n/u).at(-1);
  assert.ok(line, "descriptor reader emitted a JSON report");
  return JSON.parse(line);
}

const ORDERS_V2_METHODS = [
  {
    name: "CheckCurrentEntitlement",
    inputType: ".teck.cloud.commerce.orders.v2.CheckCurrentEntitlementRequest",
    outputType: ".teck.cloud.commerce.orders.v2.CheckCurrentEntitlementResponse",
    clientStreaming: false,
    serverStreaming: false,
  },
];
const LICENSING_V2_METHODS = [
  {
    name: "GetCurrentLicense",
    inputType: ".teck.cloud.commerce.licensing.v2.GetCurrentLicenseRequest",
    outputType: ".teck.cloud.commerce.licensing.v2.GetCurrentLicenseResponse",
    clientStreaming: false,
    serverStreaming: false,
  },
  {
    name: "VerifyLicense",
    inputType: ".teck.cloud.commerce.licensing.v2.VerifyLicenseRequest",
    outputType: ".teck.cloud.commerce.licensing.v2.VerifyLicenseResponse",
    clientStreaming: false,
    serverStreaming: false,
  },
];
const LICENSING_V2_MESSAGES = [
  "GetCurrentLicenseRequest",
  "GetCurrentLicenseResponse",
  "LicenseClaims",
  "LicenseEnvelope",
  "VerifyLicenseRequest",
  "VerifyLicenseResponse",
];

function descriptorFileFor(report, { packageName, typeName, description }) {
  const entry = report.find((candidate) => candidate.typeName === typeName);
  const file = entry && entry.missing === false ? entry.file : null;
  assert.ok(
    file,
    `compiled contract ${packageName} is missing its descriptor: the compiled assembly could not resolve message type ${typeName}, so ${description} cannot be inspected`,
  );
  assert.equal(
    file.package,
    packageName,
    `compiled message type ${typeName} must belong to package ${packageName}; found ${file.package}`,
  );
  return file;
}

function assertCompiledService(file, serviceFullName, expectedMethods) {
  assert.deepEqual(
    file.services.map((service) => service.fullName),
    [serviceFullName],
    `compiled ${file.package} must declare exactly the ${serviceFullName} service; found ${JSON.stringify(file.services.map((service) => service.fullName))}`,
  );
  assert.deepEqual(
    file.services[0].methods,
    expectedMethods,
    `compiled ${file.package} service ${serviceFullName} must expose exactly ${expectedMethods.map((method) => `${method.name}(${method.inputType}) returns (${method.outputType})`).join(", ")} as unary calls; found ${JSON.stringify(file.services[0].methods)}`,
  );
}

function assertCompiledDeclarationSet(actual, expected, kind, packageName) {
  const observed = [...actual].sort();
  const wanted = [...expected].sort();
  assert.deepEqual(
    observed,
    wanted,
    `compiled ${packageName} must declare exactly the ${kind} ${JSON.stringify(wanted)}; found ${JSON.stringify(observed)}`,
  );
}

function normalizeDescriptorField(field, packageName) {
  const ownPrefix = `.${packageName}.`;
  return {
    ...field,
    typeName: field.typeName?.startsWith(ownPrefix)
      ? field.typeName.slice(ownPrefix.length)
      : field.typeName,
  };
}

// Frozen reference for the retained v1 wire. Transcribed from the published v1
// contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; the published
// proto blobs are 404c5b912e549fe9364782113da1039222fa998f (orders.proto) and
// 3de6dedcf81f2731082df12a4e96d50441908dab (licensing.proto), both identical
// to the working-tree files. Each field records the compiled descriptor shape
// after normalizing the declaring package out of typeName, so the retained v1
// baseline and the v2 cutover are compared against the same immutable
// expectation rather than against descriptors compiled from mutable inputs.
const PINNED_V1_DESCRIPTOR_REFERENCE = JSON.parse(
  fs.readFileSync(new URL("v1/retained-descriptors.json", import.meta.url), "utf8"),
);

function assertPinnedDescriptorReference(file, reference) {
  for (const [messageName, fields] of Object.entries(reference.messages)) {
    const message = file.messages.find((candidate) => candidate.name === messageName);
    assert.ok(
      message,
      `compiled ${file.package} must declare the retained message ${messageName} from the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3`,
    );
    const observed = message.fields.map((field) => normalizeDescriptorField(field, file.package));
    assert.deepEqual(
      observed,
      fields,
      `compiled ${file.package} ${messageName} must match the retained field shape of the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; expected ${JSON.stringify(fields)}; found ${JSON.stringify(observed)}`,
    );
  }
  for (const [enumName, values] of Object.entries(reference.enums)) {
    const descriptor = file.enums.find((candidate) => candidate.name === enumName);
    assert.ok(
      descriptor,
      `compiled ${file.package} must declare the retained enum ${enumName} from the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3`,
    );
    assert.deepEqual(
      descriptor.values,
      values,
      `compiled ${file.package} ${enumName} must match the retained enum values of the published v1 contract at commit 32e6421d7595582600ceaa9411bc26454ee966d3; expected ${JSON.stringify(values)}; found ${JSON.stringify(descriptor.values)}`,
    );
  }
}

function assertCompiledV2Contract(report) {
  const ordersV2 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.orders.v2",
    typeName: "Teck.Cloud.Commerce.Orders.V2.CheckCurrentEntitlementRequest",
    description: "service Orders with its CheckCurrentEntitlement method",
  });
  const licensingV2 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.licensing.v2",
    typeName: "Teck.Cloud.Commerce.Licensing.V2.GetCurrentLicenseRequest",
    description: "service Licensing with GetCurrentLicense and VerifyLicense",
  });
  const ordersV1 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.orders.v1",
    typeName: "Teck.Cloud.Commerce.Orders.V1.GetCatalogRequest",
    description: "the compiled v1 Orders message contract",
  });
  const licensingV1 = descriptorFileFor(report, {
    packageName: "teck.cloud.commerce.licensing.v1",
    typeName: "Teck.Cloud.Commerce.Licensing.V1.GetCurrentLicenseRequest",
    description: "the compiled v1 Licensing message contract",
  });

  assertCompiledService(ordersV2, "teck.cloud.commerce.orders.v2.Orders", ORDERS_V2_METHODS);
  assertCompiledService(
    licensingV2,
    "teck.cloud.commerce.licensing.v2.Licensing",
    LICENSING_V2_METHODS,
  );
  assert.equal(
    ordersV2.services.flatMap((service) => service.methods).length +
      licensingV2.services.flatMap((service) => service.methods).length,
    3,
    "compiled v2 contracts must expose exactly three unary methods across orders.v2 and licensing.v2",
  );
  assertCompiledDeclarationSet(
    ordersV2.messages.map((message) => message.name),
    ["CheckCurrentEntitlementRequest", "CheckCurrentEntitlementResponse"],
    "messages",
    ordersV2.package,
  );
  assertCompiledDeclarationSet(
    licensingV2.messages.map((message) => message.name),
    LICENSING_V2_MESSAGES,
    "messages",
    licensingV2.package,
  );
  assertCompiledDeclarationSet(
    ordersV2.enums.map((descriptor) => descriptor.name),
    [],
    "enums",
    ordersV2.package,
  );
  assertCompiledDeclarationSet(
    licensingV2.enums.map((descriptor) => descriptor.name),
    ["RejectionCode", "Tier"],
    "enums",
    licensingV2.package,
  );
  // Anchor both compiled generations to the published v1 baseline. The v1
  // check fails loudly when its source drifts; the v2 check proves the cutover
  // preserves the retained wire without trusting the mutable v1 compilation.
  assertPinnedDescriptorReference(ordersV1, PINNED_V1_DESCRIPTOR_REFERENCE.orders);
  assertPinnedDescriptorReference(licensingV1, PINNED_V1_DESCRIPTOR_REFERENCE.licensing);
  assertPinnedDescriptorReference(ordersV2, PINNED_V1_DESCRIPTOR_REFERENCE.orders);
  assertPinnedDescriptorReference(licensingV2, PINNED_V1_DESCRIPTOR_REFERENCE.licensing);
}

function writeTemporaryHarness() {
  const parent = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-descriptor-harness-"));
  try {
    const contract = path.join(parent, "contract");
    const internal = path.join(parent, "v2");
    fs.mkdirSync(contract, { recursive: true });
    fs.mkdirSync(internal, { recursive: true });
    for (const file of ["orders.proto", "licensing.proto"]) {
      fs.copyFileSync(path.join(contractRoot, "grpc/v1", file), path.join(contract, file));
      fs.copyFileSync(path.join(contractRoot, "grpc", "v2", file), path.join(internal, file));
    }
    for (const file of [
      "Directory.Build.props",
      "Directory.Packages.props",
      "stylecop.json",
      "nuget.config",
      "global.json",
    ])
      fs.copyFileSync(path.join(repoRoot, file), path.join(parent, file));
    fs.copyFileSync(
      path.join(contractRoot, "grpc/v1/packages.lock.json"),
      path.join(contract, "packages.lock.json"),
    );
    fs.copyFileSync(
      path.join(contractRoot, "grpc/v1/Commerce.Contract.Protos.csproj"),
      path.join(contract, "Commerce.Contract.Protos.csproj"),
    );
    return {
      parent,
      contract,
      project: path.join(contract, "Commerce.Contract.Protos.csproj"),
    };
  } catch (error) {
    fs.rmSync(parent, { recursive: true, force: true });
    throw error;
  }
}

function writeIncompleteLicensingV2Harness() {
  const harness = writeTemporaryHarness();
  try {
    const project = fs.readFileSync(harness.project, "utf8");
    const withoutLicensing = project.replace(
      '    <Protobuf Include="../v2/licensing.proto" GrpcServices="None"\n              OutputDir="$(IntermediateOutputPath)internal-v2" />\n',
      "",
    );
    assert.notEqual(
      withoutLicensing,
      project,
      "the incomplete harness must omit the licensing v2 proto from the compiled project",
    );
    fs.writeFileSync(harness.project, withoutLicensing);
    return harness;
  } catch (error) {
    fs.rmSync(harness.parent, { recursive: true, force: true });
    throw error;
  }
}

function compiledHarnessAssembly(projectPath) {
  return path.join(
    path.dirname(projectPath),
    "bin",
    "Debug",
    "net11.0",
    "Commerce.Contract.Protos.dll",
  );
}

function sha256File(file) {
  return createHash("sha256").update(fs.readFileSync(file)).digest("hex");
}

test("protobuf contract compiles with locked restore and exposes the frozen v2 descriptors", () => {
  // Exactly one producer build: the locked, rebuilt harness. The descriptor
  // reader lives in the same scratch parent and only reads the assembly it
  // produced; nothing is written under the repository contract directory.
  const harness = writeTemporaryHarness();
  try {
    buildProtobufContract(harness.project);
    const harnessAssembly = compiledHarnessAssembly(harness.project);
    assert.ok(
      fs.existsSync(harnessAssembly),
      `the single locked producer build must emit the harness assembly at ${harnessAssembly}`,
    );
    const digest = sha256File(harnessAssembly);
    const { mtimeMs } = fs.statSync(harnessAssembly);
    const readerDirectory = writeDescriptorReader(
      harness.parent,
      harnessAssembly,
      googleProtobufAssembly(harness.project),
    );
    const report = readCompiledDescriptors(readerDirectory, harnessAssembly);
    assert.equal(
      sha256File(harnessAssembly),
      digest,
      "building and running the descriptor reader must leave the producer assembly byte-identical",
    );
    assert.equal(
      fs.statSync(harnessAssembly).mtimeMs,
      mtimeMs,
      "building and running the descriptor reader must not rewrite or touch the producer assembly",
    );
    assertCompiledV2Contract(report);
  } finally {
    fs.rmSync(harness.parent, { recursive: true, force: true });
  }
});

test("checker rejects a fresh build that omits the licensing v2 descriptor", () => {
  const incomplete = writeIncompleteLicensingV2Harness();
  let temporary;
  try {
    temporary = fs.mkdtempSync(path.join(os.tmpdir(), "teck-commerce-descriptor-negative-"));
    buildProtobufContract(incomplete.project, { rebuild: false });
    const harnessAssembly = compiledHarnessAssembly(incomplete.project);
    const readerDirectory = writeDescriptorReader(
      temporary,
      harnessAssembly,
      googleProtobufAssembly(incomplete.project),
    );
    const report = readCompiledDescriptors(readerDirectory, harnessAssembly);
    let failure;
    try {
      assertCompiledV2Contract(report);
    } catch (error) {
      failure = error;
    }
    assert.ok(
      failure,
      "an omitted licensing v2 proto must fail at the compiled descriptor assertion, not at a missing file",
    );
    assert.match(
      failure.message,
      /teck\.cloud\.commerce\.licensing\.v2/u,
      "the descriptor diagnostic names the missing licensing v2 package",
    );
    assert.match(
      failure.message,
      /service Licensing with GetCurrentLicense and VerifyLicense/u,
      "the descriptor diagnostic names the missing Licensing service",
    );
    assert.doesNotMatch(
      failure.message,
      /must exist after dotnet build|ENOENT|no such file/iu,
      "the descriptor failure is not a generated-file check",
    );
  } finally {
    if (temporary) fs.rmSync(temporary, { recursive: true, force: true });
    fs.rmSync(incomplete.parent, { recursive: true, force: true });
  }
});

test("checker rejects a compiled v1 field that drifts from the pinned baseline", () => {
  const harness = writeTemporaryHarness();
  let temporary;
  try {
    const ordersProto = path.join(harness.contract, "orders.proto");
    const source = fs.readFileSync(ordersProto, "utf8");
    const anchor = "message CheckCurrentEntitlementRequest {\n  string tenant_id = 1;";
    assert.ok(
      source.includes(anchor),
      "the retained v1 field-baseline mutation anchor exists in orders.proto",
    );
    fs.writeFileSync(
      ordersProto,
      source.replace(anchor, "message CheckCurrentEntitlementRequest {\n  bytes tenant_id = 1;"),
    );
    temporary = fs.mkdtempSync(
      path.join(os.tmpdir(), "teck-commerce-descriptor-baseline-negative-"),
    );
    // One locked producer build of the mutated temp harness. The descriptor
    // reader only reads the assembly it produced.
    buildProtobufContract(harness.project);
    const harnessAssembly = compiledHarnessAssembly(harness.project);
    assert.ok(
      fs.existsSync(harnessAssembly),
      `the locked producer build must emit the mutated harness assembly at ${harnessAssembly}`,
    );
    const readerDirectory = writeDescriptorReader(
      temporary,
      harnessAssembly,
      googleProtobufAssembly(harness.project),
    );
    const report = readCompiledDescriptors(readerDirectory, harnessAssembly);
    let failure;
    try {
      assertCompiledV2Contract(report);
    } catch (error) {
      failure = error;
    }
    assert.ok(
      failure,
      "a mutated retained v1 field must fail at the compiled pinned-v1 descriptor assertion",
    );
    assert.match(
      failure.message,
      /teck\.cloud\.commerce\.orders\.v1/u,
      "the descriptor diagnostic names the v1 Orders package",
    );
    assert.match(
      failure.message,
      /CheckCurrentEntitlementRequest/u,
      "the descriptor diagnostic names the retained v1 message",
    );
    assert.match(
      failure.message,
      /tenant_id/u,
      "the descriptor diagnostic names the mutated v1 field",
    );
    assert.match(
      failure.message,
      /published v1 contract/u,
      "the descriptor diagnostic names the pinned published v1 baseline",
    );
    assert.doesNotMatch(
      failure.message,
      /missing its descriptor|must exist after dotnet build|ENOENT|no such file/iu,
      "the field-baseline failure is not a descriptor-omission or generated-file check",
    );
  } finally {
    if (temporary) fs.rmSync(temporary, { recursive: true, force: true });
    fs.rmSync(harness.parent, { recursive: true, force: true });
  }
});
