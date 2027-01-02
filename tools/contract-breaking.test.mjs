import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { restoreHistoricalDocument } from "../contracts/dedicated-postgresql/http/contract-breaking.mjs";

const { scripts } = JSON.parse(fs.readFileSync("package.json", "utf8"));
const historicalFixture =
  "contracts/dedicated-postgresql/http/fixtures/openapi-2a350a0bd95db1a256bd133f24b4c2651e925f72.yaml";
const dedicatedSpec = "contracts/dedicated-postgresql/http/v1/openapi.yaml";
const dedicatedAdapter = "contracts/dedicated-postgresql/http/contract-breaking.mjs";

test("compare real Git objects, including the first CI tree and missing history", (t) => {
  const cwd = fs.mkdtempSync(path.join(os.tmpdir(), "teck-contract-base-"));
  t.after(() => fs.rmSync(cwd, { recursive: true, force: true }));
  const env = {
    ...process.env,
    PATH: [path.resolve("node_modules/.bin"), process.env.PATH].join(path.delimiter),
    GIT_DIR: undefined,
    GIT_WORK_TREE: undefined,
    GIT_INDEX_FILE: undefined,
  };
  const git = (...args) => execFileSync("git", args, { cwd, env, encoding: "utf8" }).trim();
  const write = (file, value) => fs.writeFileSync(path.join(cwd, file), value);
  const check = (base, ...files) => {
    const { status, stdout, stderr } = spawnSync("bun", ["run", ...files], {
      cwd,
      encoding: "utf8",
      env: { ...env, NX_BASE: base },
    });
    return { status, output: stdout + stderr };
  };
  git("init", "--quiet");
  const empty = git("write-tree");
  const grpc = "contracts/commerce/grpc";
  fs.mkdirSync(path.join(cwd, grpc), { recursive: true });
  write("package.json", JSON.stringify({ scripts }));
  const proto = 'syntax = "proto3"; package example.v1; message Item { string id = 1; }';
  const api = "openapi: 3.1.0\ninfo: { title: Items, version: 1.0.0 }\npaths:";
  write(`${grpc}/item.proto`, proto);
  write("api.yaml", `${api}\n  /items: { get: { responses: { "200": { description: OK } } } }`);
  git("add", ".");
  const base = git("write-tree");
  for (const tree of [empty, base]) {
    for (const command of [["contracts:diff:http", "api.yaml"], ["contracts:diff:grpc"]]) {
      const result = check(tree, ...command);
      assert.equal(result.status, 0, result.output);
    }
  }
  assert.notEqual(check("missing-base", "contracts:diff:http", "api.yaml").status, 0);
  assert.notEqual(check("missing-base", "contracts:diff:grpc").status, 0);
  write("api.yaml", `${api} {}`);
  write(`${grpc}/item.proto`, proto.replace("id = 1", "id = 2"));
  for (const command of [["contracts:diff:http", "api.yaml"], ["contracts:diff:grpc"]]) {
    const result = check(base, ...command);
    assert.notEqual(result.status, 0, result.output);
    assert.match(result.output, /removed|deleted/i);
  }
});

test("Nx selects only the owning transport for fixtures and both APIs for shared rules", () => {
  for (const [file, expected] of [
    [
      "contracts/commerce/examples/v1/example-license-state-active.json",
      ["commerce-contracts-events"],
    ],
    ["contracts/commerce/grpc/v2/licensing.proto", ["commerce-contracts-grpc"]],
    ["redocly.yaml", ["commerce-contracts-http", "dedicated-postgresql-contracts-http"]],
    ["src/apps/storefront/style.css", []],
  ]) {
    const selected = execFileSync(
      "bun",
      [
        "run",
        "nx",
        "show",
        "projects",
        "--affected",
        "--with-target=contract-lint",
        "--json",
        `--files=${file}`,
      ],
      { encoding: "utf8" },
    );
    assert.deepEqual(JSON.parse(selected).sort(), expected, file);
  }
});

test("dedicated PostgreSQL comparison restores only historical examples and preserves failure policy", (t) => {
  const cwd = fs.mkdtempSync(path.join(os.tmpdir(), "teck-pg-contract-"));
  t.after(() => fs.rmSync(cwd, { recursive: true, force: true }));
  const env = {
    ...process.env,
    GIT_DIR: undefined,
    GIT_WORK_TREE: undefined,
    GIT_INDEX_FILE: undefined,
  };
  const git = (...args) => execFileSync("git", args, { cwd, env, encoding: "utf8" }).trim();
  const write = (file, value) => {
    const target = path.join(cwd, file);
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, value);
  };
  const read = (file) => fs.readFileSync(path.join(cwd, file), "utf8");
  const run = (base) => {
    const result = spawnSync(process.execPath, [path.resolve(dedicatedAdapter), dedicatedSpec], {
      cwd,
      encoding: "utf8",
      env: { ...env, NX_BASE: base },
    });
    return { status: result.status, output: result.stdout + result.stderr };
  };
  const blobHash = (value) => {
    const result = spawnSync("git", ["hash-object", "--stdin"], {
      cwd,
      env,
      encoding: "utf8",
      input: value,
    });
    assert.equal(result.status, 0, result.stderr);
    return result.stdout.trim();
  };
  const historical = fs.readFileSync(historicalFixture, "utf8");
  const candidate = fs.readFileSync(dedicatedSpec, "utf8");
  assert.equal(blobHash(historical), "2a350a0bd95db1a256bd133f24b4c2651e925f72");
  assert.equal(
    blobHash(restoreHistoricalDocument(historical)),
    "25056b388b507cd76dbf76560e544c0e351f91a6",
  );
  git("init", "--quiet");
  const empty = git("write-tree");
  write("README.md", "Disposable repository without the dedicated PostgreSQL contract\n");
  git("add", "README.md");
  const unrelatedBase = git("write-tree");
  write(dedicatedSpec, historical);
  git("add", dedicatedSpec);
  const historicalBase = git("write-tree");
  assert.equal(
    git("rev-parse", "--verify", `${historicalBase}:${dedicatedSpec}`),
    "2a350a0bd95db1a256bd133f24b4c2651e925f72",
  );
  write(dedicatedSpec, candidate);
  const compatible = run(historicalBase);
  assert.equal(compatible.status, 0, compatible.output);
  assert.match(compatible.output, /No changes detected/);
  assert.equal(read(dedicatedSpec), candidate);
  const fresh = run(empty);
  assert.equal(fresh.status, 0, fresh.output);
  const newFile = run(unrelatedBase);
  assert.equal(newFile.status, 0, newFile.output);
  const missing = run("missing-base");
  assert.notEqual(missing.status, 0, missing.output);
  const withoutOperation = (document) => {
    const start = document.indexOf("  /v1/dedicated-database/options:\n");
    const end = document.indexOf("\n  /v1/dedicated-database/orders:\n", start);
    assert.ok(start > 0 && end > start, "expected the dedicated PostgreSQL options path");
    return document.slice(0, start) + document.slice(end + 1);
  };
  const withoutLimit = (document) => {
    const operation = document.indexOf("      operationId: listCustomerDedicatedDatabaseOrders\n");
    const line = '        - $ref: "#/components/parameters/Limit"\n';
    const limit = document.indexOf(line, operation);
    assert.ok(operation > 0 && limit > operation, "expected the customer order Limit parameter");
    return document.slice(0, limit) + document.slice(limit + line.length);
  };
  const externalRef = candidate.replace(
    '                $ref: "#/components/schemas/OrderPage"\n        "401":',
    '                $ref: "./external.yaml#/components/schemas/OrderPage"\n        "401":',
  );
  assert.notEqual(externalRef, candidate, "expected the customer OrderPage response reference");
  const expectFailure = (document, expected, base = historicalBase) => {
    write(dedicatedSpec, document);
    const result = run(base);
    assert.notEqual(result.status, 0, result.output);
    assert.match(result.output, expected, result.output);
    write(dedicatedSpec, candidate);
  };
  expectFailure(withoutOperation(candidate), /api-path-removed-without-deprecation/);
  expectFailure(withoutLimit(candidate), /warning\s+\[request-parameter-removed\]/);
  write(
    "contracts/dedicated-postgresql/http/v1/external.yaml",
    `openapi: 3.1.0
info:
  title: Local external reference fixture
  version: 1.0.0
paths: {}
components:
  schemas:
    OrderPage:
      type: object
      properties:
        items:
          type: array
          items:
            type: string
`,
  );
  expectFailure(externalRef, /disallowed external reference/);
  expectFailure("openapi: [\n", /failed to load revision spec/);
  write(dedicatedSpec, "openapi: [\n");
  git("add", dedicatedSpec);
  const malformedBase = git("write-tree");
  write(dedicatedSpec, candidate);
  const malformedBaseResult = run(malformedBase);
  assert.notEqual(malformedBaseResult.status, 0, malformedBaseResult.output);
  assert.doesNotMatch(malformedBaseResult.output, /No changes detected/);
  git("add", dedicatedSpec);
  const nativeBase = git("write-tree");
  const nativeCompatible = run(nativeBase);
  assert.equal(nativeCompatible.status, 0, nativeCompatible.output);
  expectFailure(withoutOperation(candidate), /api-path-removed-without-deprecation/, nativeBase);
});

test("Nx selects the dedicated PostgreSQL comparison and tooling suite for its inputs", () => {
  const affected = (file, target) =>
    JSON.parse(
      execFileSync(
        "bun",
        [
          "run",
          "nx",
          "show",
          "projects",
          "--affected",
          `--with-target=${target}`,
          "--json",
          `--files=${file}`,
        ],
        { encoding: "utf8" },
      ),
    );
  for (const file of [dedicatedAdapter, dedicatedSpec, historicalFixture]) {
    assert.deepEqual(
      affected(file, "contract-breaking"),
      ["dedicated-postgresql-contracts-http"],
      file,
    );
    assert.deepEqual(affected(file, "test:tooling"), ["check-contract-breaking"], file);
  }
});
