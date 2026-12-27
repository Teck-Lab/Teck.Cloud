import { execFile, spawn } from "node:child_process";
import { readdir } from "node:fs/promises";
import path from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import { promisify, stripVTControlCharacters } from "node:util";

const windows = process.platform === "win32";
const cleanupWaitMs = 2000;
// GitHub Actions sends SIGINT, waits 7.5s, sends SIGTERM, waits 2.5s, then SIGKILL.
// Bound external cancellation (including a suite cleanup already in progress) inside that budget.
const externalCancellationGraceMs = 2000;
const cancellationCodes = { SIGINT: 130, SIGTERM: 143 };

export async function projectsUnder(root) {
  const projects = [];
  async function walk(directory) {
    let entries;
    try {
      entries = await readdir(directory, { withFileTypes: true });
    } catch (error) {
      if (error.code === "ENOENT" && directory === root) return;
      throw error;
    }
    for (const entry of entries) {
      const file = `${directory}/${entry.name}`;
      if (entry.isDirectory() && entry.name !== "bin" && entry.name !== "obj") await walk(file);
      if (entry.isFile() && entry.name.endsWith(".csproj")) projects.push(file);
    }
  }
  await walk(root);
  if (!projects.length)
    throw Error(`No .csproj files found under ${root}; cannot run backend tests.`);
  return projects.sort();
}

const projectLimitsMinutes = new Map([
  ["Commerce.IntegrationTests.csproj", 25],
  ["Orders.IntegrationTests.csproj", 20],
]);

export function projectTimeoutMs(project) {
  return (projectLimitsMinutes.get(path.basename(project)) ?? 10) * 60_000;
}

function capture(stream, project, failures) {
  createInterface({ input: stream, crlfDelay: Infinity }).on("line", (raw) => {
    const line = stripVTControlCharacters(raw);
    const failed = line.match(/^\s*failed\s+([\w+]+(?:\.[\w+]+)+)(?=\s*\(|\s*$|\s+\[)/i);
    if (failed) {
      // MTP theory display names can contain argument values; keep only the identifier.
      failures.add(failed[1]);
      console.log(`${project}: failed ${failed[1]}`);
    } else if (
      /authorization|\bbearer\s|password|secret|token|cookie|api[-_]?key|[?&][\w.-]+=|:\/\/[^/\s]+@/i.test(
        line,
      )
    ) {
      console.log(`${project}: [redacted]`);
    } else if (line.trim()) {
      console.log(`${project}: ${line}`);
    }
  });
}

function rerun(project, failures) {
  const file = /^[\w./-]+$/.test(project) ? project : `'${project.replaceAll("'", "'\\''")}'`;
  const command = `dotnet test --project ${file} -c Release`;
  const [method] = failures;
  if (failures.size !== 1 || !/^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*){2,}$/.test(method)) return command;
  return `${command} -- --filter-class '${method.slice(0, method.lastIndexOf("."))}' --filter-method '${method}'`;
}

function signalGroup(pid, signal) {
  try {
    process.kill(-pid, signal);
    return true;
  } catch (error) {
    if (error.code === "ESRCH") return false;
    throw error;
  }
}

async function waitForGroupExit(pid, limitMs, cancellation) {
  const started = performance.now();
  while (signalGroup(pid, 0)) {
    const deadline = Math.min(
      started + limitMs,
      cancellation?.abortedAt == null
        ? Infinity
        : cancellation.abortedAt + externalCancellationGraceMs,
    );
    const remaining = deadline - performance.now();
    if (remaining <= 0) return false;
    await delay(Math.min(25, remaining));
  }
  return true;
}

async function stopTree(pid, graceMs, cancellation) {
  if (!pid) return;
  if (windows) {
    await promisify(execFile)("taskkill", ["/pid", String(pid), "/t", "/f"], {
      timeout: 5000,
      windowsHide: true,
    });
  } else if (signalGroup(pid, "SIGTERM") && !(await waitForGroupExit(pid, graceMs, cancellation))) {
    if (signalGroup(pid, "SIGKILL") && !(await waitForGroupExit(pid, cleanupWaitMs))) {
      throw Error("dotnet process group still alive after SIGKILL");
    }
  }
}

async function runProject(project, signal, timeoutMs, graceMs, cancellation) {
  console.log(`Testing ${project}`);
  const child = spawn(
    "dotnet",
    [
      "run",
      "--no-build",
      "-c",
      "Release",
      "--project",
      project,
      "--",
      "--minimum-expected-tests",
      "1",
    ],
    { detached: !windows, stdio: ["ignore", "pipe", "pipe"], windowsHide: true },
  );
  const failures = new Set();
  capture(child.stdout, project, failures);
  capture(child.stderr, project, failures);

  const closed = Promise.withResolvers();
  const stopped = Promise.withResolvers();
  let spawnError;
  let isClosed = false;
  let stopping = false;
  let timedOut = false;
  child.once("error", (error) => {
    spawnError = error;
  });
  child.once("close", () => {
    isClosed = true;
    closed.resolve();
  });
  function stop() {
    if (stopping) return;
    stopping = true;
    clearTimeout(timer);
    stopped.resolve(stopTree(child.pid, graceMs, cancellation).catch((error) => error));
  }
  const timer = setTimeout(() => {
    timedOut = true;
    stop();
  }, timeoutMs);
  signal.addEventListener("abort", stop, { once: true });
  // A test host may keep the pipes open after the dotnet wrapper exits.
  if (!windows) child.once("exit", stop);

  let cleanupError;
  try {
    await Promise.race([closed.promise, stopped.promise]);
    if (stopping) cleanupError = await stopped.promise;
    if (!isClosed && !cleanupError) {
      const drained = Promise.withResolvers();
      const drainTimer = setTimeout(
        () => drained.resolve(Error("dotnet output pipes still open after process cleanup")),
        cleanupWaitMs,
      );
      cleanupError = await Promise.race([closed.promise, drained.promise]);
      clearTimeout(drainTimer);
    }
  } finally {
    clearTimeout(timer);
    signal.removeEventListener("abort", stop);
  }

  if (cleanupError) {
    const detail = cleanupError.code ?? cleanupError.message;
    console.log(`${project}: process cleanup failed (${detail})`);
    child.stdout.destroy();
    child.stderr.destroy();
    child.unref();
  }
  if (signal.aborted) return "CANCELLED";

  const reasons = [];
  if (timedOut) reasons.push(`timeout after ${timeoutMs / 1000}s`);
  if (spawnError) reasons.push(`could not spawn dotnet (${spawnError.code})`);
  else if (child.signalCode) reasons.push(`signal ${child.signalCode}`);
  else if (child.exitCode !== null && child.exitCode !== 0) reasons.push(`exit ${child.exitCode}`);
  if (cleanupError) reasons.push("process cleanup failed");
  if (!reasons.length) return "PASS";

  const status = `FAIL (${reasons.join("; ")})`;
  console.log(`${project}: ${status}`);
  if (failures.size) console.log(`${project}: failed tests: ${[...failures].join(", ")}`);
  console.log(`${project}: Rerun: ${rerun(project, failures)}`);
  return status;
}

async function selectedProjects(selection) {
  if (selection === "--unit") {
    const available = await projectsUnder("tests/unit");
    if (process.env.TECK_CI_UNIT_PROJECTS === undefined) return available;
    const requested = JSON.parse(process.env.TECK_CI_UNIT_PROJECTS);
    if (
      !Array.isArray(requested) ||
      !requested.length ||
      requested.some((file) => !available.includes(file)) ||
      new Set(requested).size !== requested.length
    )
      throw Error("Invalid unit test project selection");
    return requested;
  }
  if (selection !== undefined) {
    const available = await projectsUnder("tests/integration");
    if (!available.includes(selection)) throw Error("Unknown integration test project");
    return [selection];
  }
  const [unit, integration] = await Promise.all([
    projectsUnder("tests/unit"),
    projectsUnder("tests/integration"),
  ]);
  return [...unit, ...integration];
}

export async function runQueue({
  selection,
  signal = new AbortController().signal,
  timeoutFor = projectTimeoutMs,
  graceMs = 15_000,
} = {}) {
  const projects = await selectedProjects(selection);
  const statuses = projects.map(() => "NOT RUN");
  const cancellation = { abortedAt: signal.aborted ? performance.now() : null };
  const markAborted = () => {
    cancellation.abortedAt ??= performance.now();
  };
  signal.addEventListener("abort", markAborted, { once: true });
  let next = 0;
  async function worker() {
    while (!signal.aborted && next < projects.length) {
      const index = next++;
      const project = projects[index];
      statuses[index] = await runProject(
        project,
        signal,
        timeoutFor(project),
        graceMs,
        cancellation,
      );
    }
  }
  try {
    await Promise.all([worker(), worker()]);
  } finally {
    signal.removeEventListener("abort", markAborted);
  }
  console.log("Backend test results:");
  for (const [index, project] of projects.entries()) console.log(`${project}: ${statuses[index]}`);
  return (
    cancellationCodes[signal.reason] ?? (statuses.every((status) => status === "PASS") ? 0 : 1)
  );
}

if (import.meta.main) {
  const controller = new AbortController();
  const interrupt = () => controller.abort("SIGINT");
  const terminate = () => controller.abort("SIGTERM");
  process.on("SIGINT", interrupt);
  process.on("SIGTERM", terminate);
  try {
    const [selection, ...extra] = process.argv.slice(2);
    if (extra.length) throw Error("Expected one backend test selection");
    if (selection === "--matrix") {
      console.log(JSON.stringify(await projectsUnder("tests/integration")));
    } else {
      process.exitCode = await runQueue({ selection, signal: controller.signal });
    }
  } catch (error) {
    console.error(`Backend tests: ${error.message}`);
    process.exitCode = cancellationCodes[controller.signal.reason] ?? 1;
  } finally {
    process.off("SIGINT", interrupt);
    process.off("SIGTERM", terminate);
  }
}
