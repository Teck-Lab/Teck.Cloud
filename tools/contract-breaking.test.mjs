import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";

const { scripts } = JSON.parse(fs.readFileSync("package.json", "utf8"));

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
