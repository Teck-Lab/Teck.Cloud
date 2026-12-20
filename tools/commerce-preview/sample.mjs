import { once } from "node:events";
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { createServer } from "node:net";
import { join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

export async function sample(role, run, cleanup, dev, origin) {
  const source = resolve("src/apps", role);
  const dir = mkdtempSync(resolve(`src/apps/.preview-${role}-`));
  cleanup.push(() => rmSync(dir, { recursive: true, force: true }));
  const app = join(dir, "src/app");
  mkdirSync(join(app, "[[...route]]"), { recursive: true });
  for (const file of ["package.json", "postcss.config.mjs", "next.config.mjs"])
    copyFileSync(join(source, file), join(dir, file));
  for (const file of ["layout.tsx", "globals.css"])
    copyFileSync(join(source, "src/app", file), join(app, file));
  symlinkSync(join(source, "node_modules"), join(dir, "node_modules"), "dir");
  if (dev) {
    copyFileSync(join(source, "next.config.mjs"), join(dir, "base.config.mjs"));
    writeFileSync(
      join(dir, "next.config.mjs"),
      `import config from "./base.config.mjs";export default {...config, devIndicators:false,allowedDevOrigins:[${JSON.stringify(new URL(origin).hostname)}]}`,
    );
  }
  writeFileSync(
    join(dir, "tsconfig.json"),
    JSON.stringify({
      extends: `../${role}/tsconfig.json`,
      compilerOptions: { paths: { "@/*": [`../${role}/src/*`] } },
      include: ["src/**/*.tsx", "src/**/*.jsx", "next-env.d.ts"],
    }),
  );
  copyFileSync(join(import.meta.dirname, `${role}.jsx`), join(app, "[[...route]]/page.jsx"));
  const next = join(source, "node_modules/next/dist/bin/next");
  if (!dev) await run(process.execPath, [next, "build", "--webpack"], { cwd: dir });
  const socket = createServer();
  socket.listen(0, "127.0.0.1");
  await once(socket, "listening");
  const port = socket.address().port;
  await new Promise((resolve) => socket.close(resolve));
  const url = `http://127.0.0.1:${port}`;
  const child = run(
    process.execPath,
    [next, ...(dev ? ["dev", "--webpack"] : ["start"]), "-H", "127.0.0.1", "-p", String(port)],
    { cwd: dir },
    true,
  );
  for (let i = 0; i < 120 && child.exitCode === null; i++) {
    if (
      await fetch(url, { signal: AbortSignal.timeout(15000) }).then(
        (r) => r.ok,
        () => false,
      )
    )
      return url;
    await delay(500);
  }
  throw Error("Next.js did not become ready");
}
