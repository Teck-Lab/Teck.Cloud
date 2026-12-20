import { mkdirSync, readFileSync } from "node:fs";
import { createServer } from "node:http";
import { join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "vite";

export function previewBase(id, port) {
  if (
    !/^[a-f0-9]{32}$/.test(id) ||
    !/^[1-9]\d{3,4}$/.test(port) ||
    +port < 1024 ||
    +port > 65535 ||
    port === "48971"
  ) {
    throw new Error("Invalid preview path or Multica port");
  }
  return `/${id}/${port}/`;
}

const types = {
  html: "text/html; charset=utf-8",
  js: "text/javascript",
  css: "text/css",
  svg: "image/svg+xml",
  png: "image/png",
  webp: "image/webp",
  woff2: "font/woff2",
  woff: "font/woff",
};

export async function serve(id, port) {
  const base = previewBase(id, port);
  const root = fileURLToPath(new URL("../", import.meta.url));
  let files = new Map();
  const watcher = await build({
    root,
    base,
    envDir: false,
    logLevel: "warn",
    plugins: [
      {
        name: "sample-login-only",
        enforce: "post",
        transformIndexHtml: {
          order: "pre",
          handler: (html) => html.replace("/src/main.tsx", "/preview/login.jsx"),
        },
        generateBundle: {
          order: "post",
          handler(_, bundle) {
            const next = new Map();
            for (const [name, file] of Object.entries(bundle)) {
              const type = types[name.split(".").pop()];
              if (!type) continue;
              next.set(base + (name === "index.html" ? "" : name), {
                type,
                body: file.type === "chunk" ? file.code : file.source,
              });
            }
            if (!next.has(base)) throw new Error("Missing compiled preview index");
            const assets = join(root, "vendor/keycloak-shadcn/public");
            for (const [url, name] of [
              ["favicon-32x32.png", "favicon-32x32.png"],
              ["login/teck/dist/img/keycloak-logo-text.png", "img/keycloak-logo-text.png"],
            ]) {
              next.set(base + url, { body: readFileSync(join(assets, name)), type: "image/png" });
            }
            files = next;
            console.log("Preview rebuilt. Refresh the browser to see changes.");
          },
        },
      },
    ],
    build: { watch: {}, write: false, emptyOutDir: false, sourcemap: false, copyPublicDir: false },
  });
  watcher.on("event", (event) => {
    if (event.code === "ERROR") {
      files = new Map();
      console.error("Preview build failed", event.error.message);
    }
  });
  // Only serve the current bundle. Never forward a filesystem path or expose Vite's dev server.
  const listen = (request, response) => {
    const file = files.get(request.url?.split("?")[0]);
    if (request.method !== "GET" || !file) return response.writeHead(404).end();
    response.writeHead(200, {
      "Content-Type": file.type,
      "Cache-Control": "private, no-store",
      "X-Content-Type-Options": "nosniff",
      "Content-Security-Policy":
        "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; form-action 'none'; frame-ancestors 'none'; base-uri 'none'",
    });
    response.end(file.body);
  };
  const local = createServer((request, response) => {
    if (request.url === `/ready/${id}`)
      return response.writeHead(files.has(base) ? 200 : 503).end();
    listen(request, response);
  });
  local.listen(+port, "127.0.0.1");
  const remote = createServer(listen);
  if (process.platform === "linux") {
    const dir = `/tmp/teck-preview-${process.getuid()}`;
    mkdirSync(dir, { recursive: true, mode: 0o700 });
    remote.listen(join(dir, `${id}-${port}.sock`));
  }
  const stop = async () => {
    local.close();
    if (remote.listening) remote.close();
    await watcher.close();
  };
  process.once("SIGINT", stop);
  process.once("SIGTERM", stop);
  return stop;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  process.chdir(fileURLToPath(new URL("../", import.meta.url)));
  await serve(process.argv[2], process.env.MULTICA_PORT);
}
