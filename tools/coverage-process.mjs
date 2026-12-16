import { execFileSync, spawn } from "node:child_process";
import { once } from "node:events";
import { createInterface } from "node:readline";
import { stripVTControlCharacters } from "node:util";

function capture(stream, project, failures) {
  createInterface({ input: stream, crlfDelay: Infinity }).on("line", (raw) => {
    const line = stripVTControlCharacters(raw);
    // MTP includes theory arguments in display names. Keep identifiers, never argument values.
    const failed = line.match(/^\s*failed\s+([\w+]+(?:\.[\w+]+)+)(?=\s*\(|\s*$|\s+\[)/i);
    if (failed) {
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

export async function dotnet(args, signal, { project, failures, timeout } = {}) {
  signal.throwIfAborted();
  const child = spawn("dotnet", args, {
    detached: process.platform !== "win32",
    stdio: project ? ["ignore", "pipe", "pipe"] : "inherit",
  });
  if (project) {
    capture(child.stdout, project, failures);
    capture(child.stderr, project, failures);
  }
  let escalation;
  const stop = () => {
    if (escalation) return;
    terminate(child, "SIGTERM");
    escalation = setTimeout(() => terminate(child, "SIGKILL"), 5000);
  };
  signal.addEventListener("abort", stop);
  const timer = timeout && setTimeout(stop, timeout);
  try {
    const [code, reason] = await once(child, "close");
    signal.throwIfAborted();
    if (escalation || reason || code !== 0) {
      const status = reason ? `signal ${reason}` : `exit ${code}`;
      throw Error(escalation ? `timeout (${status})` : status);
    }
  } finally {
    signal.removeEventListener("abort", stop);
    clearTimeout(timer);
    clearTimeout(escalation);
  }
}
