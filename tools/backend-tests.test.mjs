import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { parse as parseYaml } from "yaml";
import { projectTimeoutMs } from "./backend-tests.mjs";

const windows = process.platform === "win32";
const runner = new URL("./backend-tests.mjs", import.meta.url);
const A = "tests/unit/nested/A/A.csproj";
const B = "tests/unit/nested/B/B.csproj";
const C = "tests/integration/C/C.csproj";
const D = "tests/integration/D/D.csproj";
const projects = [A, B, C, D];
const method = "Backend.ExampleTests.ChecksResult";

function argsFor(project) {
  return [
    "run",
    "--no-build",
    "-c",
    "Release",
    "--project",
    project,
    "--",
    "--minimum-expected-tests",
    "1",
  ];
}

// The fake dotnet is a second name for the Node binary. `dotnet run ...` executes
// this extensionless `run` script, without relying on shell-script launchers on Windows.
const fakeDotnet = `
const fs = require('node:fs');
const { spawn } = require('node:child_process');
const { setTimeout: delay } = require('node:timers/promises');
const args = ['run', ...process.argv.slice(2)];
const project = args[args.indexOf('--project') + 1];
const mode = process.env.FIXTURE_MODE;
const name = project.split('/').at(-1).split('.')[0];
function event(type, extra = {}) {
  fs.appendFileSync('events', JSON.stringify({ type, project, ...extra }) + '\\n');
}
async function waitFor(file) {
  const deadline = Date.now() + 15000;
  while (!fs.existsSync(file)) {
    if (Date.now() >= deadline) throw Error('Fixture did not receive ' + file);
    await delay(10);
  }
}

async function main() {
  event('start', { args, pid: process.pid });
  if (mode === 'signin') {
    console.log('Keycloak browser failure: stage=customer-signin-form; browserError=unavailable');
    console.error('Keycloak browser failure: stage=admin-signin-submit; navigationStatus=400');
    console.error('Keycloak browser failure: stage=admin-signin-submit; password=private-value');
    process.exitCode = 1;
    return;
  }
  if ((mode === 'cancel' && ['A', 'B'].includes(name)) || (mode === 'timeout' && name === 'A')) {
    process.on('SIGTERM', () => {
      event('term');
      process.exit(0);
    });
    const child = spawn(process.execPath, ['-e', \`
      const fs = require('node:fs');
      process.on('SIGTERM', () => console.log('descendant received TERM'));
      setInterval(() => {}, 60000);
      fs.writeFileSync(process.argv[1] + '.tmp', String(process.pid));
      fs.renameSync(process.argv[1] + '.tmp', process.argv[1]);
    \`, name + '.descendant'], { stdio: 'inherit' });
    child.on('exit', (code) => process.exit(code ?? 2));
    return;
  }
  if (mode === 'drain') {
    if (['A', 'B'].includes(name)) {
      fs.writeFileSync(name + '.started', '');
      await waitFor(name === 'A' ? 'B.started' : 'A.started');
    } else await waitFor('finish-queued');
    if (name === 'A') {
      console.log('  failed ${method}(value: "private-theory-argument")');
      console.log('password: private-output-value');
      console.error('authorization: private-stderr-value');
    }
    if (['A', 'B'].includes(name)) await waitFor('finish-first');
  }
  console.log('fixture finished ' + name);
  event('finish');
  if (mode === 'drain' && name === 'A') process.exitCode = 255;
  if (mode === 'drain' && name === 'B') process.kill(process.pid, 'SIGTERM');
}
main().catch((error) => { console.error(error); process.exitCode = 2; });
`;

function fixture(inventory, { mode = "pass", installDotnet = true } = {}) {
  const cwd = fs.mkdtempSync(path.join(os.tmpdir(), "teck-backend-"));
  const bin = path.join(cwd, "fake-bin");
  fs.mkdirSync(bin);
  if (installDotnet) {
    if (windows) fs.copyFileSync(process.execPath, path.join(bin, "dotnet.exe"));
    else fs.symlinkSync(process.execPath, path.join(bin, "dotnet"));
    fs.writeFileSync(path.join(cwd, "run"), fakeDotnet);
  }
  for (const project of inventory) {
    const file = path.join(cwd, project);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, "");
  }
  const env = { ...process.env, FIXTURE_MODE: mode };
  delete env.NODE_OPTIONS;
  const pathKey = Object.keys(env).find((key) => key.toLowerCase() === "path") ?? "PATH";
  env[pathKey] = bin;
  const eventsPath = path.join(cwd, "events");
  fs.writeFileSync(eventsPath, "");
  return {
    cwd,
    env,
    events({ polling = false } = {}) {
      // The writer commits each record with a newline. A live read can end mid-append.
      const lines = fs.readFileSync(eventsPath, "utf8").split("\n");
      const tail = lines.pop();
      if (!polling) assert.equal(tail, "", "Incomplete event after the runner stopped");
      return lines.map(JSON.parse);
    },
  };
}

test("event polling waits for complete lines and rejects malformed records", (t) => {
  const checkout = fixture([], { installDotnet: false });
  t.after(() => fs.rmSync(checkout.cwd, { recursive: true, force: true }));
  const file = path.join(checkout.cwd, "events");
  const poll = () => checkout.events({ polling: true });

  assert.deepEqual(poll(), []);
  fs.appendFileSync(file, '{"type":"start"}\n{"type":"te');
  assert.deepEqual(poll(), [{ type: "start" }]);
  assert.throws(() => checkout.events(), /Incomplete event/);
  fs.appendFileSync(file, 'rm"}');
  assert.deepEqual(poll(), [{ type: "start" }]);
  fs.appendFileSync(file, "\n");
  assert.deepEqual(checkout.events(), [{ type: "start" }, { type: "term" }]);

  fs.appendFileSync(file, "invalid\n");
  assert.throws(poll, SyntaxError);
});

test("sign-in stages survive CI redaction while sensitive lines remain hidden", async (t) => {
  const checkout = fixture([C], { mode: "signin" });
  const { code, output } = await start(t, checkout, { nodeArgs: [fileURLToPath(runner), C] })
    .result;
  assert.equal(code, 1, output);
  assert.match(output, /stage=customer-signin-form; browserError=unavailable/);
  assert.match(output, /stage=admin-signin-submit; navigationStatus=400/);
  assert.match(output, /\[redacted\]/);
  assert.doesNotMatch(output, /private-value/);
});

test("matrix discovery covers each project and selection cannot run an arbitrary path", async (t) => {
  for (const [args, expected] of [
    [["--unit"], [A, B]],
    [[C], [C]],
    [[D], [D]],
    [["--matrix"], []],
    [["tests/integration/../bad.csproj"], []],
  ]) {
    const checkout = fixture(projects, { mode: "pass" });
    const run = start(t, checkout, { nodeArgs: [fileURLToPath(runner), ...args] });
    const { code, output } = await run.result;
    assert.equal(code, args[0].includes("..") ? 1 : 0, output);
    if (args[0] === "--matrix") assert.deepEqual(JSON.parse(output), [C, D]);
    checkArgs(checkout.events(), expected);
  }
});

// Minimal Linux containers may not reap orphaned grandchildren. A supervisor
// reaps them while Node verifies that the process group is gone before it exits.
const subreaper = `
import ctypes, os, subprocess, sys
if ctypes.CDLL(None, use_errno=True).prctl(36, 1, 0, 0, 0):
    raise OSError(ctypes.get_errno(), "PR_SET_CHILD_SUBREAPER")
runner = subprocess.Popen(sys.argv[1:])
with open("runner.pid.tmp", "w") as f:
    f.write(str(runner.pid))
os.rename("runner.pid.tmp", "runner.pid")
while True:
    try:
        pid, status = os.wait()
        if pid == runner.pid:
            runner.returncode = os.waitstatus_to_exitcode(status)
    except ChildProcessError:
        break
sys.exit(runner.returncode)
`;

function kill(pid, signal) {
  try {
    process.kill(pid, signal);
  } catch (error) {
    if (error.code !== "ESRCH") throw error;
  }
}

function start(t, checkout, { reap = false, nodeArgs = [fileURLToPath(runner)], argv } = {}) {
  const { cwd, env, events } = checkout;
  const supervised = reap && process.platform === "linux";
  const invocation = argv ?? [process.execPath, ...nodeArgs];
  const [command, ...args] = supervised
    ? ["/usr/bin/env", "python3", "-I", "-c", subreaper, ...invocation]
    : invocation;
  const child = spawn(command, args, {
    cwd,
    env: supervised ? { ...env, PATH: `${env.PATH}${path.delimiter}${process.env.PATH}` } : env,
    stdio: ["ignore", "pipe", "pipe"],
  });
  let output = "";
  let finished = false;
  for (const stream of [child.stdout, child.stderr]) {
    stream.setEncoding("utf8").on("data", (text) => {
      output += text;
    });
  }
  const result = once(child, "close").then(([code, signal]) => {
    finished = true;
    return { code, signal, output };
  });
  t.after(() => {
    try {
      if (!finished) {
        const runnerPid = path.join(cwd, "runner.pid");
        if (supervised && fs.existsSync(runnerPid))
          kill(Number(fs.readFileSync(runnerPid, "utf8")), "SIGKILL");
        else child.kill("SIGKILL");
        for (const { type, pid } of events({ polling: true }))
          if (type === "start") kill(windows ? pid : -pid, "SIGKILL");
      }
    } finally {
      fs.rmSync(cwd, { force: true, recursive: true });
    }
  });
  return {
    result,
    output: () => output,
    runnerPid: () =>
      supervised ? Number(fs.readFileSync(path.join(cwd, "runner.pid"), "utf8")) : child.pid,
  };
}

async function until(condition, message) {
  const deadline = performance.now() + 6000;
  while (!condition()) {
    assert(performance.now() < deadline, message());
    await delay(10);
  }
}

function checkSummary(output, statuses) {
  const marker = "Backend test results:\n";
  assert(output.includes(marker), output);
  assert.deepEqual(output.split(marker)[1].trim().split("\n"), statuses);
}

function checkArgs(events, expectedProjects) {
  const starts = events.filter(({ type }) => type === "start");
  assert.deepEqual(starts.map(({ project }) => project).sort(), [...expectedProjects].sort());
  for (const { project, args } of starts) assert.deepEqual(args, argsFor(project));
}

for (const [missing, present, ignored] of [
  ["unit", C, "tests/unit/Example/bin/Generated.csproj"],
  ["integration", A, "tests/integration/Example/obj/Generated.csproj"],
]) {
  test(`fails closed when the ${missing} suite set is empty`, { timeout: 8000 }, async (t) => {
    const checkout = fixture([present, ignored]);
    const { code, signal, output } = await start(t, checkout).result;
    assert.equal(signal, null);
    assert.equal(code, 1, output);
    assert(output.includes(`No .csproj files found under tests/${missing}`), output);
    assert.deepEqual(checkout.events(), []);
  });
}

test("runs every project with the required MTP arguments and succeeds when all pass", {
  timeout: 8000,
}, async (t) => {
  const checkout = fixture([D, B, C, A, "tests/architecture/Unrelated.csproj"]);
  const { code, signal, output } = await start(t, checkout).result;
  assert.equal(signal, null);
  assert.equal(code, 0, output);
  checkArgs(checkout.events(), projects);
  checkSummary(
    output,
    projects.map((project) => `${project}: PASS`),
  );
});

test("reports spawn errors for every project and fails the queue", { timeout: 8000 }, async (t) => {
  const checkout = fixture(projects, { installDotnet: false });
  const { code, signal, output } = await start(t, checkout).result;
  assert.equal(signal, null);
  assert.equal(code, 1, output);
  checkSummary(
    output,
    projects.map((project) => `${project}: FAIL (could not spawn dotnet (ENOENT))`),
  );
});

test("exit 255 and a local SIGTERM report promptly without abandoning later suites", {
  skip: windows,
  timeout: 12000,
}, async (t) => {
  const checkout = fixture(projects, { mode: "drain" });
  const run = start(t, checkout);
  await until(() => run.output().includes(`${A}: failed ${method}\n`), run.output);
  assert.doesNotMatch(run.output(), /fixture finished|Rerun:/);
  assert(
    !run.output().includes(`Testing ${C}`) && !run.output().includes(`Testing ${D}`),
    run.output(),
  );
  fs.writeFileSync(path.join(checkout.cwd, "finish-first"), "");
  const diagnostics = [
    `${A}: FAIL (exit 255)`,
    `${A}: failed tests: ${method}`,
    `${A}: Rerun: dotnet test --project ${A} -c Release -- --filter-class 'Backend.ExampleTests' --filter-method '${method}'`,
    `${B}: FAIL (signal SIGTERM)`,
    `${B}: Rerun: dotnet test --project ${B} -c Release`,
  ];
  await until(() => diagnostics.every((line) => run.output().includes(`${line}\n`)), run.output);
  assert.doesNotMatch(run.output(), /fixture finished [CD]|Backend test results:/);
  fs.writeFileSync(path.join(checkout.cwd, "finish-queued"), "");
  const { code, signal, output } = await run.result;
  assert.equal(signal, null);
  assert.equal(code, 1, output);
  const events = checkout.events();
  checkArgs(events, projects);
  const active = new Set();
  const finished = [];
  let peak = 0;
  for (const { type, project } of events) {
    if (type === "start") {
      active.add(project);
      peak = Math.max(peak, active.size);
    } else {
      assert(active.delete(project));
      finished.push(project);
    }
  }
  assert.equal(peak, 2);
  assert.deepEqual(finished.sort(), [...projects].sort());
  const completed = [output.indexOf(diagnostics[0]), output.indexOf(diagnostics[3])];
  assert(output.indexOf(`Testing ${C}`) > Math.min(...completed), output);
  assert(output.indexOf(`Testing ${D}`) > Math.max(...completed), output);
  assert.equal(output.split(`${A}: [redacted]\n`).length - 1, 2);
  assert.doesNotMatch(output, /private-(?:theory|output|stderr)/);
  checkSummary(output, [
    `${A}: FAIL (exit 255)`,
    `${B}: FAIL (signal SIGTERM)`,
    `${C}: PASS`,
    `${D}: PASS`,
  ]);
});

function descendantPids(checkout, names) {
  return names.map((name) =>
    Number(fs.readFileSync(path.join(checkout.cwd, `${name}.descendant`), "utf8")),
  );
}

function checkReaped(pids) {
  for (const pid of pids) assert.throws(() => process.kill(pid, 0), { code: "ESRCH" });
}

test("external SIGTERM cancels both active suites, kills resistant descendants and stops intake", {
  skip: windows,
  timeout: 15000,
}, async (t) => {
  const checkout = fixture(projects, { mode: "cancel" });
  const run = start(t, checkout, { reap: true });
  await until(
    () => ["A", "B"].every((name) => fs.existsSync(path.join(checkout.cwd, `${name}.descendant`))),
    run.output,
  );
  const pids = descendantPids(checkout, ["A", "B"]);
  const started = performance.now();
  process.kill(run.runnerPid(), "SIGTERM");
  const { code, signal, output } = await run.result;
  const elapsed = performance.now() - started;
  assert.equal(signal, null);
  assert.equal(code, 143, output);
  assert(elapsed < 7000, `external cancellation took ${elapsed}ms`);
  const events = checkout.events();
  checkArgs(events, [A, B]);
  assert.deepEqual(
    events
      .filter(({ type }) => type === "term")
      .map(({ project }) => project)
      .sort(),
    [A, B],
  );
  checkReaped([...pids, ...events.filter(({ type }) => type === "start").map(({ pid }) => pid)]);
  assert(output.includes(`${A}: descendant received TERM`), output);
  assert(output.includes(`${B}: descendant received TERM`), output);
  assert.doesNotMatch(output, /Rerun:|: FAIL|cleanup failed/);
  checkSummary(output, [`${A}: CANCELLED`, `${B}: CANCELLED`, `${C}: NOT RUN`, `${D}: NOT RUN`]);
});

test("external SIGINT completes before the hosted SIGINT/SIGTERM cutoff in the actual workflow step", {
  // The hosted signal fixture relies on the Linux subreaper that writes runner.pid.
  skip: process.platform !== "linux",
  timeout: 20000,
}, async (t) => {
  const workflow = parseYaml(
    fs.readFileSync(new URL("../.github/workflows/ci.yml", import.meta.url), "utf8"),
  );
  const step = workflow.jobs.unit.steps.find(({ name }) => name === "Run unit tests");
  assert.equal(step.run, "exec node tools/backend-tests.mjs --unit");
  const checkout = fixture(projects, { mode: "cancel" });
  fs.mkdirSync(path.join(checkout.cwd, "tools"));
  fs.copyFileSync(fileURLToPath(runner), path.join(checkout.cwd, "tools/backend-tests.mjs"));
  const bin = path.join(checkout.cwd, "fake-bin");
  checkout.env.PATH = `${bin}${path.delimiter}${process.env.PATH}`;
  const run = start(t, checkout, {
    reap: true,
    argv: ["/bin/bash", "--noprofile", "--norc", "-e", "-o", "pipefail", "-c", step.run],
  });
  await until(
    () =>
      ["A", "B"].every((name) => fs.existsSync(path.join(checkout.cwd, `${name}.descendant`))) &&
      fs.existsSync(path.join(checkout.cwd, "runner.pid")),
    run.output,
  );
  const pids = descendantPids(checkout, ["A", "B"]);
  const started = performance.now();
  kill(run.runnerPid(), "SIGINT");
  let finished = false;
  let sentTerm = false;
  let sentKill = false;
  const termTimer = setTimeout(() => {
    if (finished) return;
    sentTerm = true;
    kill(run.runnerPid(), "SIGTERM");
  }, 7500);
  const killTimer = setTimeout(() => {
    if (finished) return;
    sentKill = true;
    kill(run.runnerPid(), "SIGKILL");
  }, 10000);
  const { code, signal, output } = await run.result;
  finished = true;
  clearTimeout(termTimer);
  clearTimeout(killTimer);
  const elapsed = performance.now() - started;
  assert.equal(signal, null, output);
  assert.equal(sentTerm, false, `hosted sequence sent SIGTERM after ${elapsed}ms`);
  assert.equal(sentKill, false);
  assert.equal(code, 130, output);
  assert(elapsed < 7500, `hosted cancellation took ${elapsed}ms`);
  const events = checkout.events();
  checkArgs(events, [A, B]);
  checkReaped([...pids, ...events.filter(({ type }) => type === "start").map(({ pid }) => pid)]);
  assert(output.includes(`${A}: descendant received TERM`), output);
  assert(output.includes(`${B}: descendant received TERM`), output);
  assert.doesNotMatch(output, /Rerun:|: FAIL|cleanup failed/);
  checkSummary(output, [`${A}: CANCELLED`, `${B}: CANCELLED`]);
});

// Let fake dotnet install its SIGTERM handler before the timeout fires under load.
test("external cancellation shortens a per-project timeout cleanup already underway", {
  skip: windows,
  timeout: 15000,
}, async (t) => {
  const checkout = fixture(projects, { mode: "cancel" });
  const run = start(t, checkout, {
    reap: true,
    nodeArgs: [
      "--input-type=module",
      "-e",
      `import { runQueue } from ${JSON.stringify(runner.href)};
       const controller = new AbortController();
       process.on("SIGINT", () => controller.abort("SIGINT"));
       process.exitCode = await runQueue({
         signal: controller.signal,
         timeoutFor: (project) => (project === ${JSON.stringify(A)} ? 2000 : 60000),
       });`,
    ],
  });
  await until(
    () =>
      checkout
        .events({ polling: true })
        .some(({ type, project }) => type === "term" && project === A) &&
      ["A", "B"].every((name) => fs.existsSync(path.join(checkout.cwd, `${name}.descendant`))),
    run.output,
  );
  const pids = descendantPids(checkout, ["A", "B"]);
  const started = performance.now();
  process.kill(run.runnerPid(), "SIGINT");
  const { code, signal, output } = await run.result;
  const elapsed = performance.now() - started;
  assert.equal(signal, null, output);
  assert.equal(code, 130, output);
  assert(elapsed < 7500, `cancellation during timeout cleanup took ${elapsed}ms`);
  const events = checkout.events();
  checkArgs(events, [A, B]);
  checkReaped([...pids, ...events.filter(({ type }) => type === "start").map(({ pid }) => pid)]);
  assert(output.includes(`${A}: descendant received TERM`), output);
  assert(output.includes(`${B}: descendant received TERM`), output);
  assert.doesNotMatch(output, /Rerun:|: FAIL|cleanup failed/);
  checkSummary(output, [`${A}: CANCELLED`, `${B}: CANCELLED`, `${C}: NOT RUN`, `${D}: NOT RUN`]);
});

test("Commerce and Orders have evidence-backed limits and other suites have 10 minutes", () => {
  assert.equal(
    projectTimeoutMs("tests/integration/Commerce/Commerce.IntegrationTests.csproj"),
    25 * 60_000,
  );
  assert.equal(
    projectTimeoutMs("tests/integration/Orders/Orders.IntegrationTests.csproj"),
    20 * 60_000,
  );
  assert.equal(
    projectTimeoutMs("tests/integration/Commerce/Other.IntegrationTests.csproj"),
    10 * 60_000,
  );
  assert.equal(projectTimeoutMs(A), 10 * 60_000);
});

test("a per-project timeout reaps its process tree and fails the job without stopping the queue", {
  skip: windows,
  timeout: 10000,
}, async (t) => {
  const checkout = fixture(projects, { mode: "timeout" });
  const { code, signal, output } = await start(t, checkout, {
    reap: true,
    nodeArgs: [
      "--input-type=module",
      "-e",
      `import { runQueue } from ${JSON.stringify(runner.href)};
       process.exitCode = await runQueue({ timeoutFor: (project) => project === ${JSON.stringify(A)} ? 1500 : 8000, graceMs: 100 });`,
    ],
  }).result;
  assert.equal(signal, null);
  assert.equal(code, 1, output);
  const events = checkout.events();
  checkArgs(events, projects);
  assert(
    events.some(({ type, project }) => type === "term" && project === A),
    output,
  );
  checkReaped([
    ...descendantPids(checkout, ["A"]),
    events.find(({ type, project }) => type === "start" && project === A).pid,
  ]);
  assert(output.includes(`${A}: Rerun: dotnet test --project ${A} -c Release`), output);
  assert(output.includes(`${A}: descendant received TERM`), output);
  assert.doesNotMatch(output, /cleanup failed/);
  checkSummary(output, [
    `${A}: FAIL (timeout after 1.5s)`,
    `${B}: PASS`,
    `${C}: PASS`,
    `${D}: PASS`,
  ]);
});

test("CI runs only selected unit projects and rejects empty, duplicate or untrusted paths", async (t) => {
  for (const value of [[B], [], [B, B], [C], ["../other.csproj"], null]) {
    const checkout = fixture(projects, { mode: "pass" });
    checkout.env.TECK_CI_UNIT_PROJECTS = JSON.stringify(value);
    const { code, output } = await start(t, checkout, {
      nodeArgs: [fileURLToPath(runner), "--unit"],
    }).result;
    const valid = value?.length === 1 && value[0] === B;
    assert.equal(code, valid ? 0 : 1, output);
    checkArgs(checkout.events(), valid ? [B] : []);
  }
});
