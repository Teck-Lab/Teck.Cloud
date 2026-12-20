import http from "node:http";
import https from "node:https";
import { allowed } from "./routes.mjs";

const sensitive = /^(?:CF_|__cf|__cflb|__cf_bm|cf_clearance)/i;
export function appHeaders(input) {
  const headers = {};
  for (const [name, value] of Object.entries(input)) {
    if (
      /^(?:accept|accept-language|content-type|content-length|user-agent|origin|referer|range|if-range|if-none-match|rsc|next-action|next-router-state-tree|next-router-prefetch|next-url|x-deployment-id)$/.test(
        name,
      )
    )
      headers[name] = value;
  }
  if (input.cookie)
    headers.cookie = input.cookie
      .split(";")
      .map((c) => c.trim())
      .filter((c) => !sensitive.test(c))
      .join("; ");
  return headers;
}

export function previewHandler({ role, id, sites, stack, html }) {
  const origin = sites[role];
  return async (req, res) => {
    const reject = (code = 404) => {
      if (res.headersSent) res.destroy();
      else res.writeHead(code, { "cache-control": "no-store" }).end();
    };
    try {
      if (req.headers.host !== new URL(origin).host || !allowed(role, req.url)) return reject();
      if (!["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE"].includes(req.method))
        return reject(405);
      if (!["GET", "HEAD"].includes(req.method) && req.headers.origin !== origin)
        return reject(403);
      if (req.url.startsWith("/_review/")) {
        if (req.url !== `/_review/${id}`) return reject();
        return res.writeHead(303, { location: "/", "cache-control": "no-store" }).end();
      }
      if (html) {
        if (role === "commerce" && req.method === "GET" && requestPath(req.url) === "/enrolled")
          return res.writeHead(303, { location: "/", "cache-control": "no-store" }).end();
        if (requestPath(req.url) !== "/" || req.method !== "GET") return reject();
        const body = await html();
        res.writeHead(200, {
          "content-type": "text/html; charset=utf-8",
          "cache-control": "no-store",
          "x-frame-options": "DENY",
        });
        return res.end(body);
      }
      const target = stack.destinations[role];
      const local = new URL(target);
      const internal = role === "identity" || role === "payment";
      const headers = {
        ...appHeaders(req.headers),
        host: internal ? local.host : new URL(origin).host,
        "accept-encoding": "identity",
      };
      if (!internal) headers["x-forwarded-proto"] = new URL(origin).protocol.slice(0, -1);
      if (internal && headers.origin === origin) headers.origin = target;
      if (internal && headers.referer?.startsWith(`${origin}/`))
        headers.referer = target + headers.referer.slice(origin.length);
      const client = local.protocol === "https:" ? https : http;
      const upstream = client.request(
        local,
        {
          path: req.url,
          headers,
          method: req.method,
          ca: stack.trust,
          timeout: 30000,
          agent: false,
        },
        async (reply) => {
          try {
            const out = {
              "cache-control": "private, no-store",
              "referrer-policy": "same-origin",
              "x-content-type-options": "nosniff",
              "x-frame-options": "DENY",
            };
            for (const key of [
              "content-type",
              "content-disposition",
              "content-security-policy",
              "vary",
              "x-action-revalidated",
              "x-nextjs-redirect",
              "x-action-redirect",
              "location",
              "content-encoding",
            ]) {
              const value = reply.headers[key];
              if (value)
                out[key] = stack.destinations.identity
                  ? value.replaceAll(stack.destinations.identity, sites.identity)
                  : value;
            }
            if (reply.headers["set-cookie"])
              out["set-cookie"] = reply.headers["set-cookie"].filter(
                (v) => !sensitive.test(v) && !/(?:^|;)\s*domain=/i.test(v),
              );
            if (role === "identity" && out["content-type"]?.startsWith("text/html")) {
              const chunks = [];
              let size = 0;
              for await (const part of reply) {
                size += part.length;
                if (size > 2097152) throw Error("Oversized identity response");
                chunks.push(part);
              }
              const page = Buffer.concat(chunks).toString().replaceAll(target, origin);
              res.writeHead(reply.statusCode, out);
              return res.end(page);
            }
            res.writeHead(reply.statusCode, out);
            reply.on("error", () => res.destroy()).pipe(res);
          } catch {
            reject(502);
          }
        },
      );
      upstream.on("timeout", () => upstream.destroy()).on("error", () => reject(502));
      res.on("close", () => upstream.destroy());
      req.pipe(upstream);
    } catch {
      reject(502);
    }
  };
}
function requestPath(url) {
  return url.split("?")[0];
}
