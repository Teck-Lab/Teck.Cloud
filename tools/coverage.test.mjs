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
  for (const file of fs.globSync("coverage*.mjs", { cwd: import.meta.dirname })) {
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
      ? Buffer.from(${JSON.stringify(projects.join("\0"))}) : '10.0.401';
    childProcess.spawn = (command, args) => {
      const child = new EventEmitter();
      child.stdout = new PassThrough();
      child.stderr = new PassThrough();
      if (args[0] === 'build') {
        setImmediate(() => child.emit('close', 0));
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
  return { run, projects, cache, summary: path.join(root, ".artifacts/coverage/summary.json") };
}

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
