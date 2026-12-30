import { spawnSync } from "node:child_process";
import { closeSync, openSync } from "node:fs";
import { isAbsolute } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

// flock(2) locks the open file description. The parent keeps the descriptor
// after the short-lived flock command exits, even across different checkouts.
export async function acquireWorkerTestSlot(signal, env = process.env) {
  signal.throwIfAborted();
  const file = env.TECK_HEAVY_TEST_LOCK;
  if (!file || env.TECK_HEAVY_TEST_HELD === "1") return;
  if (process.platform !== "linux" || !isAbsolute(file)) {
    throw new Error("The shared test slot requires an absolute Linux lock path");
  }
  const fd = openSync(file, "a", 0o600);
  const started = performance.now();
  let nextMessage = 0;
  try {
    for (;;) {
      signal.throwIfAborted();
      const result = spawnSync("flock", ["-n", "-E", "75", "3"], {
        stdio: ["ignore", "ignore", "ignore", fd],
        timeout: 5000,
      });
      if (result.error) throw result.error;
      if (result.status === 0) return () => closeSync(fd);
      if (result.status !== 75) throw new Error("Cannot lock the shared worker test slot");
      const seconds = Math.floor((performance.now() - started) / 1000);
      if (seconds >= 3600) throw new Error("Worker test slot unavailable after one hour");
      if (seconds >= nextMessage) {
        console.log(`Waiting for the shared worker test slot (${seconds}s)`);
        nextMessage = seconds + 30;
      }
      await delay(1000, undefined, { signal });
    }
  } catch (error) {
    closeSync(fd);
    throw error;
  }
}
