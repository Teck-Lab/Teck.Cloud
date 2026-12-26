import { dlopen, read } from "bun:ffi";
import { spawn } from "node:child_process";
import { closeSync, readdirSync, readFileSync, readlinkSync, writeSync } from "node:fs";

const protocol = 3;
const WNOHANG = 1;
const WEXITED = 4;
const WNOWAIT = 0x01000000;
const WALL = 0x40000000; // Include clone children, across all threads.
const ECHILD = 10;
const EINTR = 4;
const P_PIDFD = 3;
const info = new Uint8Array(128); // Linux siginfo_t
let killAfter;
let wake;

function shutdown() {
  killAfter ??= performance.now() + 5000;
  wake?.();
}
process.on("SIGTERM", shutdown);
process.on("SIGINT", shutdown);

function report(message) {
  const line = `Commerce supervision: ${message}\n`;
  if (writeSync(protocol, line) !== line.length) throw new Error("Incomplete supervisor message");
}

function directChildren() {
  const self = String(process.pid);
  const tasks = `/proc/${self}/task`;
  const threads = readdirSync(tasks);
  if (!threads.includes(self) || readlinkSync("/proc/self") !== self) {
    throw new Error("Cannot observe child processes");
  }
  const children = new Set();
  for (const thread of threads) {
    let list;
    try {
      list = readFileSync(`${tasks}/${thread}/children`, "utf8");
    } catch (error) {
      // A Bun worker thread can finish between readdir and read. Its children transfer
      // to another thread; the next pass will find them and only ECHILD proves emptiness.
      if (thread !== self && error.code === "ENOENT") continue;
      throw error;
    }
    for (const pid of list.split(/\s+/)) {
      if (!pid) continue;
      if (!/^[1-9]\d*$/.test(pid) || Number(pid) > 0x7fffffff) {
        throw new Error("Invalid child process");
      }
      children.add(Number(pid));
    }
  }
  return children;
}

function establishBoundary() {
  const { symbols } = dlopen("libc.so.6", {
    prctl: { args: ["i32", "u64", "u64", "u64", "u64"], returns: "i32" },
    fcntl: { args: ["i32", "i32", "i32"], returns: "i32" },
    waitpid: { args: ["i32", "u64", "i32"], returns: "i32" },
    waitid: { args: ["i32", "i32", "ptr", "i32"], returns: "i32" },
    __errno_location: { args: [], returns: "ptr" },
    pidfd_open: { args: ["i32", "u32"], returns: "i32" },
    pidfd_send_signal: { args: ["i32", "i32", "u64", "u32"], returns: "i32" },
  });
  // PR_SET_CHILD_SUBREAPER; F_SETFD/FD_CLOEXEC keeps the protocol out of the leader.
  if (symbols.prctl(36, 1, 0, 0, 0) !== 0 || symbols.fcntl(protocol, 2, 1) !== 0) {
    throw new Error("Cannot establish supervision");
  }
  directChildren();
  const fd = symbols.pidfd_open(process.pid, 0);
  if (fd < 0) throw new Error("Cannot acquire process handles");
  try {
    if (symbols.pidfd_send_signal(fd, 0, 0n, 0) !== 0) throw new Error("Cannot signal processes");
  } finally {
    closeSync(fd);
  }
  report("ready");
  return symbols;
}

let libc;
try {
  libc = establishBoundary();
} catch {
  console.log("Commerce supervision: unavailable");
  process.exit(1);
}
const errno = libc.__errno_location();

// A task's children list can omit live processes during reparenting. Only the kernel's
// ECHILD after Bun reaped the leader proves the entire subreaper boundary is empty.
function reapAndCheckEmpty() {
  // Bound each pass so a stream of exits can't starve signals or cancellation.
  for (let count = 0; count < 256; count++) {
    const pid = libc.waitpid(-1, 0n, WNOHANG | WALL);
    if (pid === 0) return false;
    if (pid > 0) continue;
    const error = read.i32(errno);
    if (error === ECHILD) return true;
    if (error === EINTR) continue;
    shutdown();
    return false;
  }
  return false;
}

function signalChild(pid, signal) {
  // Pin identity, then prove this is still our child without consuming Bun's exit event.
  const fd = libc.pidfd_open(pid, 0);
  if (fd < 0) return;
  try {
    if (libc.waitid(P_PIDFD, fd, info, WEXITED | WNOHANG | WNOWAIT | WALL) === 0) {
      libc.pidfd_send_signal(fd, signal, 0n, 0);
    }
  } finally {
    closeSync(fd);
  }
}

let leader;
let code;
let drainUntil;
function exited(status) {
  code = status ?? 1;
  drainUntil = performance.now() + 1000;
  wake?.();
}

try {
  const [command, ...args] = process.argv.slice(2);
  leader = spawn(command, args, { stdio: ["ignore", "inherit", "inherit"] });
  leader.once("exit", exited);
  leader.once("error", () => {
    if (!leader.pid) exited(1);
    shutdown();
  });
} catch {
  exited(1);
  shutdown();
}

let descendants = false;
for (;;) {
  try {
    if (code !== undefined) {
      if (reapAndCheckEmpty()) break;
      if (!killAfter && !descendants && performance.now() >= drainUntil) {
        descendants = true;
        report(`leader exited ${code} descendants`);
      }
    }
    if (killAfter || code === undefined) {
      for (const pid of directChildren()) {
        if (pid !== leader?.pid && libc.waitpid(pid, 0n, WNOHANG | WALL) !== 0) continue;
        // Retry even beyond the runner's deadline; never abandon an occupied boundary.
        if (killAfter) signalChild(pid, performance.now() < killAfter ? 15 : 9);
      }
    }
  } catch {
    shutdown();
  }
  await new Promise((resolve) => {
    const timer = setTimeout(resolve, !killAfter && code === undefined ? 1000 : 50);
    wake = () => {
      clearTimeout(timer);
      resolve();
    };
  });
  wake = undefined;
}

const clean = !killAfter && !descendants;
process.exitCode = clean ? code : 1;
try {
  if (clean) report(`leader exited ${code} clean`);
  report("boundary empty");
} catch {
  process.exitCode = 1;
}
