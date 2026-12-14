import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { delimiter, join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const helper = fileURLToPath(new URL("./keycloak-image-proof.mjs", import.meta.url));
const resolver = fileURLToPath(
  new URL("../src/apps/keycloak-theme/image/build.mjs", import.meta.url),
);
const a = `sha256:${"a".repeat(64)}`;
const b = `sha256:${"b".repeat(64)}`;
const consumerA = "c".repeat(64);
const consumerB = "d".repeat(64);

function fixture(t) {
  const dir = mkdtempSync(join(tmpdir(), "keycloak-proof-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const env = { ...process.env };
  for (const key of Object.keys(env)) {
    if (key.startsWith("TECK_CI_KEYCLOAK_") || key === "ASPIRE_CONTAINER_RUNTIME") delete env[key];
  }
  const proof = mkdtempSync(join(dir, "receipts-"));
  const activation = {
    TECK_CI_KEYCLOAK_PREBUILT: "1",
    TECK_CI_KEYCLOAK_IMAGE_ID: a,
    TECK_CI_KEYCLOAK_PROOF_DIR: proof,
  };
  const calls = join(dir, "calls");
  env.PATH = `${dir}${delimiter}${env.PATH}`;
  env.FAKE_DOCKER_CALLS = calls;
  writeFileSync(
    join(dir, "docker"),
    `#!${process.execPath}
const fs = require('node:fs');
const args = process.argv.slice(2);
fs.appendFileSync(process.env.FAKE_DOCKER_CALLS, JSON.stringify(args) + '\\n');
if (args[0] === 'build') process.exit(0);
if (args[0] !== 'image' || args[1] !== 'inspect' || !process.env.FAKE_DOCKER_ID) process.exit(1);
process.stdout.write(process.env.FAKE_DOCKER_ID + '\\n');
`,
    { mode: 0o700 },
  );
  writeFileSync(
    join(dir, "jq"),
    `#!${process.execPath}
process.stdout.write('localhost/teck/keycloak:fixture\\n');
`,
    { mode: 0o700 },
  );
  const call = (script, args, overlay = {}, input) =>
    spawnSync(process.execPath, [script, ...args], {
      env: { ...env, ...overlay },
      input,
      encoding: "utf8",
      timeout: 15_000,
    });
  const commands = () => readFileSync(calls, "utf8").trim().split("\n").map(JSON.parse);
  return { dir, proof, activation, call, calls, commands };
}

function passed(result) {
  assert.equal(result.status, 0, result.stderr || result.error?.message);
}

function failed(result, message) {
  assert.equal(result.status, 1, result.stdout || result.error?.message);
  if (message) assert.match(result.stderr, message);
}

test("activation compares the loaded engine ID and never exports a rejected artifact", (t) => {
  const { dir, proof, call, commands } = fixture(t);
  const sidecar = join(dir, "keycloak.image-id");
  const githubEnv = join(dir, "github-env");
  writeFileSync(githubEnv, "");
  const run = (id) => call(helper, ["activate", dir, proof, githubEnv], { FAKE_DOCKER_ID: id });
  failed(run(a));
  for (const content of ["malformed\n", `${a}\n${b}\n`, `${a}\n\n`, a]) {
    writeFileSync(sidecar, content);
    failed(run(a), /sidecar/);
  }
  writeFileSync(sidecar, `${a}\n`);
  failed(run(b), /does not match/);
  failed(run(""), /lookup failed/);
  assert.equal(readFileSync(githubEnv, "utf8"), "");
  passed(run(a));
  assert.equal(
    readFileSync(githubEnv, "utf8"),
    `TECK_CI_KEYCLOAK_PREBUILT=1\nTECK_CI_KEYCLOAK_IMAGE_ID=${a}\nTECK_CI_KEYCLOAK_PROOF_DIR=${proof}\n`,
  );
  assert.ok(
    commands().every(
      (args) => args.join(" ") === "image inspect --format {{.Id}} localhost/teck/keycloak:fixture",
    ),
  );
});

test("the prebuilt resolver never falls back to build; default mode still builds missing images", (t) => {
  const { proof, activation, call, calls, commands } = fixture(t);
  writeFileSync(calls, "");
  const run = (overlay = {}, args = ["--if-changed"]) => call(resolver, args, overlay);
  for (const invalid of [
    { ...activation, TECK_CI_KEYCLOAK_PREBUILT: "" },
    { ...activation, TECK_CI_KEYCLOAK_IMAGE_ID: "" },
    { ...activation, TECK_CI_KEYCLOAK_IMAGE_ID: `${a}\n` },
    { ...activation, TECK_CI_KEYCLOAK_PROOF_DIR: "relative" },
    { ...activation, ASPIRE_CONTAINER_RUNTIME: "podman" },
  ])
    failed(run(invalid), /requires complete activation/);
  failed(run(activation, []), /requires complete activation/);
  assert.equal(readFileSync(calls, "utf8"), "");
  failed(run({ ...activation, FAKE_DOCKER_ID: "" }));
  failed(run({ ...activation, FAKE_DOCKER_ID: b }));
  assert.deepEqual(readdirSync(proof), []);
  passed(run({ ...activation, FAKE_DOCKER_ID: a }));
  const [receipt] = readdirSync(proof);
  assert.match(receipt, /^resolver-[1-9][0-9]*\.txt$/);
  assert.equal(readFileSync(join(proof, receipt), "utf8"), `${a}\n`);
  assert.deepEqual(
    commands().map((args) => args.slice(0, 4)),
    Array(3).fill(["image", "inspect", "--format", "{{.Id}}"]),
  );
  writeFileSync(calls, "");
  passed(run({ FAKE_DOCKER_ID: "" }));
  assert.deepEqual(
    commands().map(([verb]) => verb),
    ["image", "build"],
  );
});

function receipts(t) {
  const f = fixture(t);
  const file = (name, value) => writeFileSync(join(f.proof, name), value);
  const complete = (key, container, id = a) => file(`completed-${key}.txt`, `${container} ${id}\n`);
  const expect = (projects, identityOnly) =>
    f.call(
      helper,
      ["expect-aspire", f.proof, identityOnly],
      f.activation,
      JSON.stringify(projects),
    );
  const verify = (lane) => f.call(helper, ["verify", f.proof, lane], f.activation);
  return { file, complete, expect, verify };
}

test("two selected Aspire projects require both distinct successful completions", (t) => {
  const { file, complete, expect, verify } = receipts(t);
  passed(expect(["Identity.E2ETests", "Redis.Sentinel.E2ETests"], "false"));
  file("resolver-42.txt", `${a}\n`);
  complete("aspire-identity", consumerA);
  failed(verify("aspire"), /Missing Keycloak completion: aspire-foundation/);
  complete("aspire-foundation", consumerA);
  failed(verify("aspire"), /Reused Keycloak container/);
  complete("aspire-foundation", consumerB, b);
  failed(verify("aspire"), /Invalid Keycloak completion/);
  complete("aspire-foundation", consumerB);
  const result = verify("aspire");
  passed(result);
  assert.match(result.stdout, /verified aspire-foundation/);
  assert.match(result.stdout, /verified aspire-identity/);
});

test("static proof rejects absent or malformed receipts and requires each compiled pass", (t) => {
  const { file, complete, verify } = receipts(t);
  failed(verify("static"), /Missing Keycloak resolver/);
  file("resolver-42.txt", `${a}\n\n`);
  failed(verify("static"), /Invalid Keycloak resolver/);
  file("resolver-42.txt", `${a}\n`);
  complete("static-dynamic", consumerA);
  failed(verify("static"), /Missing Keycloak completion: static-static/);
  complete("static-static", consumerB);
  passed(verify("static"));
  complete("aspire-identity", "e".repeat(64));
  failed(verify("static"), /Unexpected Keycloak proof file/);
});

for (const [label, projects, identityOnly, key] of [
  [
    "Identity exclusion",
    ["Identity.E2ETests", "Redis.Sentinel.E2ETests"],
    "true",
    "aspire-identity",
  ],
  ["Redis only", ["Redis.Sentinel.E2ETests"], "false", "aspire-foundation"],
  ["other projects", ["Other.E2ETests"], "false", null],
]) {
  test(`${label} has an independent expected completion set`, (t) => {
    const { file, complete, expect, verify } = receipts(t);
    failed(expect([], "false"));
    failed(expect(["Other.E2ETests"], "true"));
    failed(expect(["Other.E2ETests", "Other.E2ETests"], "false"));
    failed(expect(projects, "FALSE"));
    passed(expect(projects, identityOnly));
    failed(expect(projects, identityOnly));
    file("resolver-42.txt", `${a}\n`);
    if (key) {
      failed(verify("aspire"), new RegExp(key));
      complete(key, consumerA);
      passed(verify("aspire"));
    } else {
      const result = verify("aspire");
      passed(result);
      assert.match(result.stdout, /runtime proof: not applicable/);
      complete("aspire-identity", consumerA);
      failed(verify("aspire"), /Unexpected Keycloak proof file/);
    }
  });
}
