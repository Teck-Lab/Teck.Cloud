import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { mergeReports, percentages, verifyBaseline } from "./coverage-lib.mjs";

const report = (hits) => ({
  "Example.dll": {
    "/repo/src/example.cs": {
      Example: {
        Method: {
          Lines: { 1: hits, 2: 0 },
          Branches: [
            { Offset: 1, Path: 0, Ordinal: 0, Hits: hits },
            { Offset: 1, Path: 1, Ordinal: 1, Hits: 0 },
          ],
        },
      },
    },
  },
});
test("merges coverage without double counting lines or branches", () => {
  assert.deepEqual(percentages(mergeReports([report(0), report(1)]), ["Example"]), {
    Example: { line: 50, branch: 50 },
  });
});
test("fails on missing assemblies and either kind of regression", () => {
  assert.throws(() => percentages(mergeReports([]), ["Missing"]));
  const baseline = { Example: { line: 50, branch: 50 } };
  assert.throws(() => verifyBaseline({}, baseline));
  assert.throws(() => verifyBaseline({ Example: { line: 49, branch: 60 } }, baseline));
  assert.throws(() => verifyBaseline({ Example: { line: 60, branch: 49 } }, baseline));
  verifyBaseline({ Example: { line: 60, branch: 60 } }, baseline);
});

// Run the actual CLI in a disposable checkout. Only dotnet is simulated; closing on
// the next turn lets both workers start, without racing a wall-clock deadline.
function fixture(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "teck."));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const put = (file, content) => {
    const target = path.join(root, file);
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, content);
  };
  for (const file of fs.globSync(["coverage*.mjs", "worker-test-slot.mjs"], {
    cwd: import.meta.dirname,
  })) {
    if (!file.endsWith(".test.mjs"))
      put(`tools/${file}`, fs.readFileSync(path.join(import.meta.dirname, file)));
  }
  fs.mkdirSync(path.join(root, "src/services"), { recursive: true });
  fs.mkdirSync(path.join(root, "tests/integration"), { recursive: true });
  put("src/shared/Example/Example.csproj", "<Project />");
  put("tools/coverage-baseline.json", JSON.stringify({ Example: { line: 50, branch: 50 } }));
  const projects = ["A", "B", "C", "D"].map((name) => `tests/unit/${name}/${name}.csproj`);
  for (const project of projects) put(project, "<Project />");
  put(".artifacts/coverage/B/coverage.old.json", JSON.stringify(report(1)));
  put(".artifacts/coverage/summary.json", "stale");
  put(".artifacts/coverage/orphan/coverage.old.json", JSON.stringify(report(1)));
  put(
    "fixture.mjs",
    `
    import childProcess from 'node:child_process';
    import { EventEmitter } from 'node:events';
    import fs from 'node:fs';
    import { syncBuiltinESMExports } from 'node:module';
    import path from 'node:path';
    import { PassThrough } from 'node:stream';
    console.error = console.log;
    const outcomes = JSON.parse(process.env.OUTCOMES);
    const raw = ${JSON.stringify(JSON.stringify(report(1)))};
    let active = 0;
    childProcess.execFileSync = (command, args) => command === 'git'
      ? Buffer.from(${JSON.stringify(projects.join("\0"))}) : '11.0.101';
    childProcess.spawn = (command, args) => {
      const child = new EventEmitter();
      child.stdout = new PassThrough();
      child.stderr = new PassThrough();
      if (['build', 'restore'].includes(args[0])) {
        console.log('command', ...args);
        child.stdout.end('password=private-value\\n');
        child.stderr.end();
        setImmediate(() => child.emit('close', outcomes[args[0]] === 'exit' ? 1 : 0));
        return child;
      }
      const directory = args[args.indexOf('--results-directory') + 1];
      const name = path.basename(args[args.indexOf('--project') + 1], '.csproj');
      const outcome = outcomes[name];
      console.log('active', ++active);
      if (outcome === 'cancel') {
        child.stdout.write('captured before cancellation\\n');
        setImmediate(() => {
          if (name === 'A') process.emit('SIGTERM', 'SIGTERM');
          child.emit('close', null, 'SIGTERM');
        });
        return child;
      }
      setImmediate(() => {
        fs.mkdirSync(directory, { recursive: true });
        if (outcome === 'exit') {
          child.stderr.write('failed Demo.Tests.Fails(token: "private-value") (1ms)\\n');
          child.stderr.write('Assertion failed at line 42\\n');
          child.stderr.write('client_secret=private-value\\n');
        }
        if (outcome !== 'missing') fs.writeFileSync(path.join(directory, 'coverage.test.json'), outcome === 'empty' ? '{}' : raw);
        if (outcome === 'duplicate') fs.writeFileSync(path.join(directory, 'coverage.extra.json'), raw);
        child.stdout.end();
        child.stderr.end();
        --active;
        console.log('finished', name);
        if (outcome === 'startup') child.emit('error', Object.assign(new Error('spawn'), { code: 'ENOENT' }));
        child.emit('close', outcome === 'exit' ? 1 : outcome === 'signal' ? null : 0, outcome === 'signal' ? 'SIGTERM' : null);
      });
      return child;
    };
    syncBuiltinESMExports();
  `,
  );
  const cache = path.join(root, "cache");
  const run = (outcomes, ...args) => {
    const result = spawnSync(
      process.execPath,
      ["--import", "./fixture.mjs", "tools/coverage.mjs", ...args],
      {
        cwd: root,
        env: {
          ...process.env,
          NX_BASE: "",
          TECK_COVERAGE_CACHE_DIR: cache,
          OUTCOMES: JSON.stringify(outcomes),
        },
        encoding: "utf8",
        timeout: 10000,
      },
    );
    assert.ifError(result.error);
    return { status: result.status, log: result.stdout + result.stderr };
  };
  return {
    run,
    projects,
    cache,
    summary: path.join(root, ".artifacts/coverage/summary.json"),
    baseline: path.join(root, "tools/coverage-baseline.json"),
  };
}

test("coverage uses one locked restore and stops before tests on preparation failures", (t) => {
  const { run } = fixture(t);
  const failed = run({ restore: "exit" });
  assert.notEqual(failed.status, 0);
  assert.match(failed.log, /command restore Teck.Cloud.slnx --locked-mode/);
  assert.doesNotMatch(failed.log, /command build|active \d|private-value/);
  const build = run({ build: "exit" });
  assert.notEqual(build.status, 0);
  assert.equal(build.log.match(/command restore/g)?.length, 1);
  assert.equal(build.log.match(/command build/g)?.length, 1);
  assert.match(build.log, /command build Teck.Cloud.slnx -c Release --no-restore/);
  assert.doesNotMatch(build.log, /active \d|private-value/);
  const reused = run({}, "--no-restore");
  assert.equal(reused.status, 0, reused.log);
  assert.doesNotMatch(reused.log, /command restore/);
  assert.match(reused.log, /command build .*--no-restore/);
  assert.doesNotMatch(run({}, "--reports-only").log, /command (restore|build)/);
});

function silentPreparation(t, command, options) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "teck-idle-"));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  fs.writeFileSync(
    path.join(root, "dotnet"),
    `#!/bin/sh
echo "$*" >> calls
echo "password=private-value"
${command}
`,
    { mode: 0o700 },
  );
  const result = spawnSync(
    process.execPath,
    [
      "--input-type=module",
      "-e",
      `
    import { prepareCoverage } from ${JSON.stringify(new URL("./coverage-process.mjs", import.meta.url).href)};
    await prepareCoverage(new AbortController().signal, ${JSON.stringify(options)});
  `,
    ],
    {
      cwd: root,
      env: { ...process.env, PATH: `${root}:${process.env.PATH}` },
      encoding: "utf8",
      timeout: 8000,
    },
  );
  assert.ifError(result.error);
  assert.notEqual(result.status, 0);
  const calls = fs.readFileSync(path.join(root, "calls"), "utf8").trim().split("\n");
  return { root, calls, result };
}

test("a hard timeout stays terminal while a quiet process drains", {
  skip: process.platform === "win32",
}, (t) => {
  // The process ignores TERM long enough to cross the idle deadline during cleanup.
  const { calls, result } = silentPreparation(t, "trap '' TERM\nexec sleep 1", {
    inspectMs: 100,
    timeout: 300,
    idleMs: 500,
  });
  assert.equal(calls.length, 1, result.stdout);
  assert.match(result.stderr, /timeout \(/);
  assert.doesNotMatch(result.stdout + result.stderr, /BUILD_STALLED|Retrying once/);
});

test("a silent preparation retries once with one node and keeps server reuse and private evidence", {
  skip: process.platform === "win32",
}, (t) => {
  const { root, calls, result } = silentPreparation(t, "exec sleep 30", {
    inspectMs: 100,
    idleMs: 250,
  });
  assert.match(result.stderr, /BUILD_STALLED/);
  assert.equal(calls.length, 2);
  assert.match(calls[0], /^restore .*--locked-mode/);
  assert.equal(calls[1], `${calls[0]} -m:1`);
  const dir = path.join(root, ".artifacts/build-diagnostics");
  const log = path.join(dir, fs.readdirSync(dir)[0]);
  const evidence = fs.readFileSync(log, "utf8");
  assert.equal(fs.statSync(log).mode & 0o077, 0);
  assert.match(evidence, /restore quiet, pid=/);
  assert.doesNotMatch(evidence + result.stdout, /private-value/);
});

test("two failing workers report immediately, drain in bounds and never publish partial coverage", (t) => {
  const { run, projects, cache, summary } = fixture(t);
  const { status, log } = run({ A: "exit", B: "missing" }, "--seed-cache");
  assert.equal(status, 1, log);
  assert.deepEqual(
    [...log.matchAll(/active (\d+)/g)].map((match) => Number(match[1])),
    [1, 2, 2, 2],
  );
  const early = log.slice(0, log.indexOf("finished C"));
  assert.match(early, /A\.csproj.*exit 1.*Demo\.Tests\.Fails/);
  assert.match(early, /A\.csproj.*Assertion failed at line 42/);
  assert.ok(
    early.includes(
      `dotnet test --project ${projects[0]} -c Release -- --filter-class 'Demo.Tests' --filter-method 'Demo.Tests.Fails'`,
    ),
  );
  assert.match(early, /B\.csproj.*expected one coverage report, found 0/i);
  assert.ok(early.includes(`dotnet test --project ${projects[1]} -c Release\n`));
  assert.doesNotMatch(log, /private-value/);
  assert.deepEqual(
    log
      .split("\n")
      .filter((line) => /\.csproj: (FAIL|PASS)/.test(line))
      .map((line) => line.split(" ").slice(0, 2).join(" ")),
    projects.map((project, i) => `${project}: ${i < 2 ? "FAIL" : "PASS"}`),
  );
  assert.equal(fs.existsSync(summary), false);
  assert.deepEqual(
    fs
      .readdirSync(cache)
      .map((file) => JSON.parse(fs.readFileSync(path.join(cache, file))).project)
      .sort(),
    projects.slice(2),
  );
  assert.equal(run({}, "--reports-only", "--seed-cache").status, 1);
  assert.equal(fs.existsSync(summary), false);
});

test("two workers complete all four projects and aggregate fresh and reused coverage", (t) => {
  const { run, projects, summary } = fixture(t);
  const { status, log } = run({}, "--seed-cache");
  assert.equal(status, 0, log);
  assert.deepEqual(
    log.split("\n").filter((line) => line.endsWith(": PASS")),
    projects.map((project) => `${project}: PASS`),
  );
  assert.doesNotMatch(log, /active [3-9]/);
  const fresh = JSON.parse(fs.readFileSync(summary));
  assert.deepEqual(fresh, { Example: { line: 50, branch: 50 } });
  const reused = run({}, "--incremental");
  assert.equal(reused.status, 0, reused.log);
  assert.doesNotMatch(reused.log, /active \d/);
  assert.deepEqual(JSON.parse(fs.readFileSync(summary)), fresh);
  assert.equal(run({}, "--reports-only", "--seed-cache").status, 0);
});

test("baseline update creates a missing baseline and replaces it on improvement", (t) => {
  const { run, baseline } = fixture(t);
  fs.unlinkSync(baseline);
  const initial = run({}, "--update-baseline");
  assert.equal(initial.status, 0, initial.log);
  const expected = { Example: { line: 50, branch: 50 } };
  assert.deepEqual(JSON.parse(fs.readFileSync(baseline, "utf8")), expected);

  fs.writeFileSync(baseline, JSON.stringify({ Example: { line: 25, branch: 25 } }));
  const updated = run({}, "--reports-only", "--update-baseline");
  assert.equal(updated.status, 0, updated.log);
  assert.deepEqual(JSON.parse(fs.readFileSync(baseline, "utf8")), expected);
  assert.throws(() => fs.statSync(`${baseline}.lock`), { code: "ENOENT" });
});

test("baseline update preserves corrupt or higher baselines and another writer's lock", (t) => {
  const { run, baseline } = fixture(t);
  const lock = `${baseline}.lock`;
  for (const contents of ["", JSON.stringify({ Example: { line: 60, branch: 50 } })]) {
    fs.writeFileSync(baseline, contents);
    assert.equal(run({}, "--update-baseline").status, 1);
    assert.equal(fs.readFileSync(baseline, "utf8"), contents);
    assert.throws(() => fs.statSync(lock), { code: "ENOENT" });
  }

  const contents = JSON.stringify({ Example: { line: 25, branch: 25 } });
  fs.writeFileSync(baseline, contents);
  fs.writeFileSync(lock, "pending baseline");
  const blocked = run({}, "--reports-only", "--update-baseline");
  assert.equal(blocked.status, 1);
  assert.match(blocked.log, /EEXIST/);
  assert.equal(fs.readFileSync(baseline, "utf8"), contents);
  assert.equal(fs.readFileSync(lock, "utf8"), "pending baseline");
});

test("startup, signal, empty and duplicate reports each fail without stopping intake", (t) => {
  const { run, summary } = fixture(t);
  const { status, log } = run({ A: "startup", B: "signal", C: "empty", D: "duplicate" });
  assert.equal(status, 1, log);
  assert.match(log, /A\.csproj.*ENOENT/);
  assert.match(log, /B\.csproj.*SIGTERM/);
  assert.match(log, /C\.csproj.*invalid coverage report/i);
  assert.match(log, /D\.csproj.*found 2/);
  assert.equal(fs.existsSync(summary), false);
});

test("job cancellation preserves logs and stops both workers without test failure reruns", (t) => {
  const { run, summary } = fixture(t);
  const { status, log } = run({ A: "cancel", B: "cancel" });
  assert.notEqual(status, 0, log);
  assert.match(log, /A\.csproj: captured before cancellation/);
  assert.match(log, /A\.csproj: CANCELLED/);
  assert.match(log, /B\.csproj: CANCELLED/);
  assert.match(log, /C\.csproj: NOT RUN/);
  assert.match(log, /D\.csproj: NOT RUN/);
  assert.doesNotMatch(log, /dotnet test|: FAIL|finished [CD]/);
  assert.equal(fs.existsSync(summary), false);
});

function killFixtureDescendant(pidFile) {
  if (!fs.existsSync(pidFile)) return;
  try {
    process.kill(Number(fs.readFileSync(pidFile, "utf8")), "SIGKILL");
  } catch (error) {
    if (error.code !== "ESRCH") throw error;
  }
}

test("cancellation reaps a TERM-resistant descendant after the dotnet wrapper closes", {
  skip: process.platform === "win32",
}, () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "teck."));
  const ready = path.join(root, "descendant.pid");
  const stopped = path.join(root, "wrapper.stopped");
  try {
    fs.writeFileSync(
      path.join(root, "dotnet"),
      `#!/bin/sh
trap 'touch "$WRAPPER_STOPPED"; exit 0' TERM
"$NODE" -e '
  const fs = require("node:fs");
  process.on("SIGTERM", () => {});
  const ready = process.env.DESCENDANT_PID;
  fs.writeFileSync(ready + ".tmp", String(process.pid));
  fs.renameSync(ready + ".tmp", ready);
  setInterval(() => {}, 60000);
' &
wait "$!"
`,
      { mode: 0o700 },
    );
    const script = `
import assert from "node:assert/strict";
import fs from "node:fs";
import { setTimeout as delay } from "node:timers/promises";
import { dotnet } from ${JSON.stringify(new URL("./coverage-process.mjs", import.meta.url).href)};
const controller = new AbortController();
const cancelled = Error("cancelled");
const ready = process.env.DESCENDANT_PID;
let descendant;
const child = dotnet([], controller.signal, { graceMs: 250 });
const rejected = assert.rejects(child, (error) => error === cancelled);
try {
  const deadline = performance.now() + 2000;
  while (!fs.existsSync(ready) && performance.now() < deadline) await delay(10);
  descendant = Number(fs.readFileSync(ready, "utf8"));
  controller.abort(cancelled);
  await rejected;
  assert(fs.existsSync(process.env.WRAPPER_STOPPED), "the wrapper did not exit on TERM");
  assert.throws(() => process.kill(descendant, 0), { code: "ESRCH" });
  descendant = undefined;
} finally {
  controller.abort(cancelled);
  if (descendant) {
    try { process.kill(descendant, "SIGKILL"); }
    catch (error) { if (error.code !== "ESRCH") throw error; }
  }
}
`;
    const nodeArgs = [process.execPath, "--input-type=module", "-e", script];
    // Minimal Linux containers may not reap orphans. Adopt the real dotnet
    // descendant here so the test doesn't depend on PID 1 to reap dead processes.
    const command =
      process.platform === "linux"
        ? [
            "python3",
            "-I",
            "-c",
            `
import ctypes, os, subprocess, sys
if ctypes.CDLL(None, use_errno=True).prctl(36, 1, 0, 0, 0):
    raise OSError(ctypes.get_errno(), "PR_SET_CHILD_SUBREAPER")
runner = subprocess.Popen(sys.argv[1:])
while True:
    try:
        pid, status = os.wait()
        if pid == runner.pid:
            runner.returncode = os.waitstatus_to_exitcode(status)
    except ChildProcessError:
        break
sys.exit(runner.returncode)
`,
            ...nodeArgs,
          ]
        : nodeArgs;
    const result = spawnSync(command[0], command.slice(1), {
      env: {
        ...process.env,
        PATH: `${root}${path.delimiter}${process.env.PATH}`,
        NODE: process.execPath,
        DESCENDANT_PID: ready,
        WRAPPER_STOPPED: stopped,
      },
      encoding: "utf8",
      timeout: 6000,
    });
    assert.ifError(result.error);
    assert.equal(result.status, 0, result.stderr);
  } catch (error) {
    killFixtureDescendant(ready);
    throw error;
  } finally {
    fs.rmSync(root, { recursive: true, force: true });
  }
});
