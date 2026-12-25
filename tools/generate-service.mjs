import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { validateServiceLayout } from "./verify-service-layout.mjs";

const repository = path.resolve(import.meta.dirname, "..");
const services = "src/services";
const identifier = /^[A-Z][A-Za-z0-9]*$/;

function checkName(value, pattern, key) {
  assert(
    value && pattern.test(value) && !/^(?:con|prn|aux|nul|com\d|lpt\d)$/i.test(value),
    `Invalid --${key}`,
  );
}

// A service name is also a solution-wide project and test suite prefix.
export function plan([kind, ...args], root = repository) {
  assert(["service", "command", "query", "endpoint"].includes(kind), "Unknown template");
  const isService = kind === "service";
  const allowed = new Set(["name", "domain"]);
  if (!isService) for (const key of ["service", "capability", "version", "model"]) allowed.add(key);
  if (kind === "endpoint") for (const key of ["method", "resource", "scope"]) allowed.add(key);
  const values = Object.create(null);
  let preview = false;
  while (args.length) {
    const option = args.shift();
    if (option === "--dry-run") {
      preview = true;
      continue;
    }
    const key = option.slice(2);
    assert(
      option.startsWith("--") && allowed.has(key) && !(key in values) && args.length,
      `Unexpected or incomplete option ${option}`,
    );
    values[key] = args.shift();
  }
  checkName(values.name, identifier, "name");
  const owner = isService ? values.name : values.service;
  checkName(owner, identifier, "service");
  const slug = owner.toLowerCase();
  const existing = fs
    .readdirSync(path.join(root, services), { withFileTypes: true })
    .filter(
      (entry) => entry.isDirectory() && fs.existsSync(path.join(root, services, entry.name, slug)),
    )
    .map((entry) => entry.name);
  if (isService) assert.equal(existing.length, 0, "Service already exists");
  else {
    assert.equal(existing.length, 1, "Expected exactly one owning service");
    values.domain ??= existing[0];
    assert.equal(values.domain, existing[0], "Wrong owning domain");
  }
  checkName(values.domain, /^[a-z][a-z0-9]*$/, "domain");
  assert.notEqual(values.domain, "gateway", "Gateways have a separate layout");
  const directory = [services, values.domain, slug].join("/");
  const host = `${directory}/${owner}.Host`;
  const suites = [
    `unit/${owner}.UnitTests`,
    `integration/${owner}.IntegrationTests`,
    `architecture/${owner}.Architecture.UnitTests`,
  ].map((s) => `tests/${s}`);
  const destinations = isService ? [directory, ...suites] : [];
  if (!isService) {
    const application = `${directory}/${owner}.Application`;
    for (const layer of [application, host]) {
      assert(
        fs.existsSync(path.join(root, layer, `${path.basename(layer)}.csproj`)),
        `Expected service project: ${layer}`,
      );
    }
    checkName(values.capability, identifier, "capability");
    values.version ??= "1";
    checkName(values.version, /^[1-9]\d{0,3}$/, "version");
    if (values.model !== undefined)
      checkName(values.model, /^(?:[A-Za-z_]\w*\.)+[A-Z]\w*$/, "model");
    const isQuery = kind === "query" || values.method === "GET";
    const defaultType = isQuery
      ? `${application}/Items/ReadModels/${owner}ItemReadModel.cs`
      : `${directory}/${owner}.Domain/Aggregates/${owner}Items/${owner}Item.cs`;
    assert(
      values.model || fs.existsSync(path.join(root, defaultType)),
      "Specify --model with the fully qualified aggregate or read model",
    );
    destinations.push(
      [application, values.capability, "Features", values.name, `V${values.version}`].join("/"),
    );
    if (kind === "endpoint") {
      checkName(values.method, /^(GET|POST|PUT|PATCH|DELETE)$/, "method");
      for (const key of ["resource", "scope"]) {
        if (values[key] !== undefined) checkName(values[key], /^[a-zA-Z][a-zA-Z0-9._:-]*$/, key);
      }
      destinations.push(`${host}/Http/${values.name}`);
    }
  }
  for (const dest of destinations) {
    let dir = root;
    for (const segment of dest.split("/")) {
      dir = path.join(dir, segment);
      assert(
        !fs.lstatSync(dir, { throwIfNoEntry: false })?.isSymbolicLink(),
        `Refusing linked path: ${dir}`,
      );
    }
    assert(!fs.existsSync(dir), `Refusing existing directory: ${dest}`);
  }
  const parameters = Object.entries(values).map(
    ([key, v]) => `--${key === "version" ? "api-version" : key}=${v}`,
  );
  return { kind, owner, directory, host, suites, parameters, preview };
}

export function instantiate(args, root = repository) {
  const { kind, owner, host, suites, parameters, preview } = plan(args, root);
  const run = (file, argv, env = process.env) =>
    execFileSync(file, argv, { cwd: root, env, stdio: "inherit" });
  // Use the templates from this checkout even if the user has another branch installed.
  const home = fs.mkdtempSync(path.join(os.tmpdir(), "teck-new-"));
  try {
    const env = {
      ...process.env,
      DOTNET_CLI_HOME: home,
      DOTNET_NOLOGO: "1",
      DOTNET_GENERATE_ASPNET_CERTIFICATE: "false",
    };
    run("dotnet", ["new", "install", path.join(repository, "templates")], env);
    run(
      "dotnet",
      [
        "new",
        `teck-${kind}`,
        ...parameters,
        "--output",
        ".",
        "--no-update-check",
        ...(preview ? ["--dry-run"] : []),
      ],
      env,
    );
  } finally {
    fs.rmSync(home, { recursive: true, force: true });
  }
  if (preview) return;
  return { kind, owner, host, suites };
}

export function addServiceProjects(root, host, suites) {
  const tests = suites.map((s) => `${s}/${path.basename(s)}.csproj`);
  const layers = fs.globSync(`${path.posix.dirname(host)}/*/*.csproj`, { cwd: root });
  // SDK 11 recursively adds shared references by default, including duplicate projects.
  execFileSync(
    "dotnet",
    ["sln", "Teck.Cloud.slnx", "add", "--include-references", "false", ...layers, ...tests],
    { cwd: root, stdio: "inherit" },
  );
  return tests;
}

function generate(args) {
  const request = instantiate(args);
  if (!request) return;
  const { kind, owner, host, suites } = request;
  const root = repository;
  const run = (file, argv) => execFileSync(file, argv, { cwd: root, stdio: "inherit" });
  const errors = validateServiceLayout(root);
  assert.equal(errors.length, 0, errors.join("\n"));
  if (kind === "service") {
    const projects = addServiceProjects(root, host, suites);
    run("bun", ["run", "sync"]);
    for (const project of projects) run("dotnet", ["restore", project]);
    for (const project of projects) run("dotnet", ["build", project, "--no-restore"]);
  } else {
    run("dotnet", ["build", `${host}/${owner}.Host.csproj`, "-p:RestoreLockedMode=true"]);
    console.log(
      "Complete the generated handler, verify ownership and regenerate the service's static Wolverine handlers.",
    );
  }
}

if (import.meta.main) generate(process.argv.slice(2));
