import { execFileSync, spawn } from "node:child_process";
import { once } from "node:events";
import fs from "node:fs";
import path from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import { stripVTControlCharacters } from "node:util";
import { acquireWorkerTestSlot } from "./worker-test-slot.mjs";

function capture(stream, project, failures, progress) {
  createInterface({ input: stream, crlfDelay: Infinity }).on("line", (raw) => {
    const line = stripVTControlCharacters(raw);
    // MTP includes theory arguments in display names. Keep identifiers, never argument values.
    const failed = line.match(/^\s*failed\s+([\w+]+(?:\.[\w+]+)+)(?=\s*\(|\s*$|\s+\[)/i);
    if (failed && failures) {
      failures.add(failed[1]);
      console.log(`${project}: failed ${failed[1]}`);
    } else if (
      /authorization|\bbearer\s|password|secret|token|cookie|api[-_]?key|[?&][\w.-]+=|:\/\/[^/\s]+@/i.test(
        line,
      )
    ) {
      if (progress) progress("[redacted]");
      else console.log(`${project}: [redacted]`);
    } else if (line.trim()) {
      if (progress) progress(line);
      else console.log(`${project}: ${line}`);
    }
  });
}

export function rerun(project, failures) {
  const file = /^[\w./-]+$/.test(project) ? project : `'${project.replaceAll("'", "'\\''")}'`;
  const command = `dotnet test --project ${file} -c Release`;
  const [method] = failures;
  if (failures.size !== 1 || !/^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*){2,}$/.test(method)) return command;
  // xUnit's MTP --filter-method takes the fully qualified method, not just its last segment.
  return `${command} -- --filter-class '${method.slice(0, method.lastIndexOf("."))}' --filter-method '${method}'`;
}

// dotnet run owns a test host, so terminate the process tree, not only the CLI wrapper.
function terminate(child, signal) {
  if (!child.pid) return;
  try {
    if (process.platform === "win32") {
      execFileSync("taskkill", ["/pid", String(child.pid), "/t", "/f"], {
        stdio: "ignore",
        timeout: 5000,
      });
    } else {
      process.kill(-child.pid, signal);
    }
  } catch (error) {
    if (error.code !== "ESRCH") child.kill(signal);
  }
}

function processGroupAlive(pid) {
  try {
    process.kill(-pid, 0);
    return true;
  } catch (error) {
    if (error.code === "ESRCH") return false;
    if (error.code === "EPERM") return true;
    throw error;
  }
}

async function waitForProcessGroup(pid, deadline) {
  while (processGroupAlive(pid)) {
    const remaining = deadline - performance.now();
    if (remaining <= 0) return false;
    await delay(Math.min(25, remaining));
  }
  return true;
}

async function stopProcessTree(child, graceMs) {
  terminate(child, "SIGTERM");
  if (!child.pid || process.platform === "win32") return;
  if (await waitForProcessGroup(child.pid, performance.now() + graceMs)) return;
  // The detached group can outlive the dotnet wrapper (and its close event).
  terminate(child, "SIGKILL");
  if (!(await waitForProcessGroup(child.pid, performance.now() + 2000))) {
    throw Error("dotnet process group still alive after SIGKILL");
  }
}

// Sample only the process group created for this invocation. Never log argv,
// environment, URLs or socket endpoints. Counters survive quiet MSBuild targets.
function sampleGroup(pid) {
  if (!pid || process.platform !== "linux") return [];
  const samples = [];
  for (const id of fs.readdirSync("/proc")) {
    if (!/^\d+$/.test(id)) continue;
    try {
      const read = (file) => fs.readFileSync(`/proc/${id}/${file}`, "utf8");
      const stat = read("stat");
      const fields = stat.slice(stat.lastIndexOf(")") + 2).split(" ");
      if (Number(fields[2]) !== pid) continue;
      const io = read("io");
      const sockets = fs.readdirSync(`/proc/${id}/fd`).filter((fd) => {
        try {
          return fs.readlinkSync(`/proc/${id}/fd/${fd}`).startsWith("socket:");
        } catch {
          return false;
        }
      }).length;
      samples.push({
        pid: Number(id),
        parent: Number(fields[1]),
        state: fields[0],
        cpuTicks: Number(fields[11]) + Number(fields[12]),
        read: Number(io.match(/^rchar: (\d+)/m)?.[1] ?? 0),
        written: Number(io.match(/^wchar: (\d+)/m)?.[1] ?? 0),
        sockets,
      });
    } catch {
      /* A child may exit between enumeration and sampling. */
    }
  }
  return samples;
}

function watchPreparation(child, phase, record, stop, { inspectMs, idleMs }) {
  let timer;
  let previous;
  let closed = false;
  function schedule() {
    if (closed) return;
    clearTimeout(timer);
    timer = setTimeout(inspect, inspectMs);
  }
  function inspect() {
    const current = sampleGroup(child.pid);
    record(`${phase} quiet, pid=${child.pid}, processes=${JSON.stringify(current)}`);
    if (
      previous &&
      !current.some((p) => {
        const old = previous.find((item) => item.pid === p.pid);
        return (
          !old || p.cpuTicks > old.cpuTicks + 100 || p.read > old.read || p.written > old.written
        );
      })
    ) {
      stop("stall");
      return;
    }
    previous = current;
    timer = setTimeout(inspect, idleMs - inspectMs);
  }
  schedule();
  return {
    progress(line) {
      previous = undefined;
      schedule();
      record(line);
    },
    close() {
      closed = true;
      clearTimeout(timer);
    },
  };
}

export async function prepareCoverage(
  signal,
  { restored = false, inspectMs = 120_000, idleMs = 300_000, timeout = 1_800_000 } = {},
) {
  const directory = ".artifacts/build-diagnostics";
  fs.mkdirSync(directory, { recursive: true, mode: 0o700 });
  const file = path.join(directory, `coverage-${Date.now()}-${process.pid}.log`);
  const fd = fs.openSync(file, "wx", 0o600);
  console.log(`Coverage preparation log: ${file}`);
  const record = (line) => {
    const entry = `${new Date().toISOString()} ${line}`;
    fs.writeSync(fd, `${entry}\n`);
    console.log(entry);
  };
  const phases = [["build", "Teck.Cloud.slnx", "-c", "Release", "--no-restore"]];
  if (!restored)
    phases.unshift(["restore", "Teck.Cloud.slnx", "--locked-mode", "-p:Configuration=Release"]);
  let singleNode = false;
  try {
    for (const args of phases) {
      for (;;) {
        const command = singleNode ? [...args, "-m:1"] : args;
        record(`Starting dotnet ${command.join(" ")}`);
        try {
          await dotnet(command, signal, { record, inspectMs, idleMs, timeout });
          record(`${args[0]} succeeded`);
          break;
        } catch (error) {
          record(`${args[0]} failed: ${error.code ?? error.message}`);
          if (error.code !== "BUILD_STALLED" || singleNode || signal.aborted) throw error;
          singleNode = true;
          record("No progress. Retrying once with a single MSBuild node.");
        }
      }
    }
  } finally {
    fs.closeSync(fd);
  }
}

export async function dotnet(args, signal, options = {}) {
  const release = options.project?.startsWith("tests/integration/")
    ? await acquireWorkerTestSlot(signal)
    : undefined;
  try {
    return await runDotnet(args, signal, options, release);
  } finally {
    release?.();
  }
}

async function runDotnet(
  args,
  signal,
  { project, failures, timeout, graceMs = 5000, record, inspectMs, idleMs } = {},
  ownsSlot,
) {
  signal.throwIfAborted();
  const child = spawn("dotnet", args, {
    env: ownsSlot ? { ...process.env, TECK_HEAVY_TEST_HELD: "1" } : process.env,
    detached: process.platform !== "win32",
    stdio: project || record ? ["ignore", "pipe", "pipe"] : "inherit",
  });
  if (project) {
    capture(child.stdout, project, failures);
    capture(child.stderr, project, failures);
  }
  let stopping;
  let stopReason;
  let rejectCleanup;
  const cleanupFailure = new Promise((_, reject) => {
    rejectCleanup = reject;
  });
  const stop = (cause) => {
    if (!stopping) {
      stopReason = cause;
      watch?.close();
      stopping = stopProcessTree(child, graceMs);
      stopping.catch(rejectCleanup);
    }
  };
  const abort = () => stop("cancel");
  signal.addEventListener("abort", abort);
  const watch = record && watchPreparation(child, args[0], record, stop, { inspectMs, idleMs });
  if (watch) {
    capture(child.stdout, args[0], undefined, watch.progress);
    capture(child.stderr, args[0], undefined, watch.progress);
  }
  const timer = timeout && setTimeout(stop, timeout, "deadline");
  try {
    // Descendants may also keep the wrapper's stdio open; a hard cleanup failure
    // must not be hidden behind a close event that never arrives.
    const [code, reason] = await Promise.race([once(child, "close"), cleanupFailure]);
    clearTimeout(timer);
    if (stopping) await stopping;
    signal.throwIfAborted();
    if (stopReason === "stall") {
      throw Object.assign(new Error(`${args[0]} stalled`), { code: "BUILD_STALLED" });
    }
    if (stopping || reason || code !== 0) {
      const status = reason ? `signal ${reason}` : `exit ${code}`;
      throw Error(stopping ? `timeout (${status})` : status);
    }
  } finally {
    watch?.close();
    signal.removeEventListener("abort", abort);
    clearTimeout(timer);
  }
}
