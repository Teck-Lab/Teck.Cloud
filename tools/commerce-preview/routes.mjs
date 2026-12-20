import { readFileSync } from "node:fs";
import { parse } from "yaml";

export const roles = [
  "storefront",
  "admin",
  "api",
  "commerce",
  "shop",
  "staff",
  "identity",
  "payment",
];
export function origins(host, port) {
  if (host && !/^preview-[a-z0-9-]{1,32}(?:\.[a-z0-9-]+)+\.[a-z]+$/.test(host))
    throw Error("Invalid preview worker");
  if (!host && (!Number.isInteger(port) || port < 1024 || port > 65535))
    throw Error("Invalid local port");
  return Object.fromEntries(
    roles.map((role) => [
      role,
      host ? `https://${role}-${host}` : `http://${role}.localhost:${port}`,
    ]),
  );
}
export function declarations(host, id, hot = false) {
  if (!/^[a-f0-9]{32}$/.test(id)) throw Error("Invalid checkout ID");
  const sites = origins(host);
  return roles
    .slice(0, 4)
    .map((role) =>
      [
        `[environments.${role}]`,
        'label = "Teck.Cloud ' +
          role +
          ({ api: " (OpenAPI)", commerce: " (Aspire)" }[role] ?? " (sample data)") +
          '"',
        `start = "node tools/commerce-preview/start.mjs ${role} ${id}${hot && ["admin", "storefront"].includes(role) ? " --hot" : ""}"`,
        `url = "${sites[role]}/_review/${id}"`,
        `ready = "http://127.0.0.1:$MULTICA_PORT/ready/${id}"`,
        'ttl = "4h"',
        "",
      ].join("\n"),
    )
    .join("\n");
}

export function allowed(role, raw) {
  const path = raw.split("?")[0];
  if (
    !roles.includes(role) ||
    !/^\/(?!\/)/.test(path) ||
    /[\\#\s]/.test(raw) ||
    /(?:\.\.|%(?:25|2e|2f|5c|00)|;)/i.test(path)
  )
    return false;
  if (role === "identity")
    return /^\/(?:resources\/[a-zA-Z0-9/_.-]+|realms\/commerce-(?:customer|admin)\/(?:protocol\/openid-connect\/auth|login-actions\/[a-zA-Z0-9/_-]+))$/.test(
      path,
    );
  if (role === "payment") return /^\/c\/pay\/[a-zA-Z0-9_-]+$/.test(path);
  return (
    !/^\/(?:__next|_next\/(?:hmr|webpack-hmr|image|development|server))/.test(path) &&
    !path.endsWith(".map")
  );
}
export function apiModel() {
  return Object.fromEntries(
    ["customer", "admin"].map((name) => [
      name,
      parse(
        readFileSync(
          new URL(`../../docs/contracts/commerce/v1/${name}.openapi.yaml`, import.meta.url),
          "utf8",
        ),
      ),
    ]),
  );
}
export function escapeHtml(text) {
  return String(text)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}
export function page(title, body) {
  return (
    '<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>' +
    title +
    "</title><style>body{font:16px/1.6 system-ui;margin:4vh auto;padding:0 24px;max-width:980px;color:#192735;background:#f6f8fa}h1{letter-spacing:-.04em}details,article{background:white;border:1px solid #dfe5e9;padding:16px;margin:12px 0;border-radius:10px;overflow-wrap:anywhere}summary{cursor:pointer}pre{white-space:pre-wrap}a{color:#056357;font-weight:600}small{color:#526075}input{font:inherit;padding:8px;width:90%}</style><small>TECK.CLOUD &nbsp; / &nbsp; PRIVATE PREVIEW</small><h1>" +
    title +
    "</h1>" +
    body +
    "</html>"
  );
}
export function explorer() {
  const docs = apiModel();
  let body =
    '<p>Contract reference · requests are not sent to the services.</p><input type="search" placeholder="Filter by operation or path" aria-label="Filter operations">';
  for (const [name, doc] of Object.entries(docs)) {
    body += `<h2>${name} gateway</h2>`;
    for (const [path, item] of Object.entries(doc.paths))
      for (const [method, op] of Object.entries(item)) {
        if (!/^(get|put|post|patch|delete)$/.test(method)) continue;
        body +=
          "<details><summary><strong>" +
          method.toUpperCase() +
          "</strong> " +
          escapeHtml(path) +
          "</summary><pre>" +
          escapeHtml(JSON.stringify(op, null, 2)) +
          "</pre></details>";
      }
    body +=
      "<details><summary>Component schemas</summary><pre>" +
      escapeHtml(JSON.stringify(doc.components, null, 2)) +
      "</pre></details>";
  }
  return page(
    "Commerce API",
    body +
      '<script>document.querySelector("input").oninput=e=>{for(const d of document.querySelectorAll("details")) d.hidden=!d.textContent.toLowerCase().includes(e.target.value.toLowerCase())}</script>',
  );
}
