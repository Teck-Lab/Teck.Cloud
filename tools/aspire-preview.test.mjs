import assert from "node:assert/strict";
import test from "node:test";
import { launchEnvironment, preview, previewCertDirs, render, reserve } from "./aspire-preview.mjs";

test("Linux preview children trust .NET development certificates alongside existing roots", () => {
  const home = "/home/agent";
  const trust = "/home/agent/.aspnet/dev-certs/trust";
  assert.equal(previewCertDirs(home), `${trust}:/etc/ssl/certs`);
  assert.equal(previewCertDirs(home, ""), `${trust}:/etc/ssl/certs`);
  const custom = `${trust}:/custom/roots:/etc/ssl/certs`;
  assert.equal(previewCertDirs(home, "/custom/roots:/etc/ssl/certs"), custom);
  assert.equal(previewCertDirs(home, custom), custom);
});

test("managed launch uses only the supervisor's staff MFA mode", () => {
  const inherited = { PATH: "/bin", Commerce__RequireMfa: "true" };
  const passwordOnly = launchEnvironment({ requireMfa: false }, inherited);
  assert.equal(passwordOnly.PATH, "/bin");
  assert.ok(!("Commerce__RequireMfa" in passwordOnly));
  assert.equal(launchEnvironment({ requireMfa: true }, inherited).Commerce__RequireMfa, "true");
  assert.equal(launchEnvironment(undefined, inherited).Commerce__RequireMfa, "true");
});

test("each launch has an exclusive slot until release", async () => {
  const claim = () => reserve(`test-preview-${process.pid}`);
  const a = await claim();
  const b = await claim();
  try {
    assert.notEqual(a.id, b.id);
    await assert.rejects(claim(), /occupied/);
    await a.close();
    const reused = await claim();
    assert.equal(reused.id, a.id);
    await reused.close();
  } finally {
    await a.close();
    await b.close();
  }
});

test("only exact worker addresses and real ports are accepted", () => {
  assert.throws(() => preview("41000/../../", "tecklab.dk", 1));
  assert.throws(() => preview("41000", "evil.example", 1));
  assert.throws(() => preview("41000", "tecklab.dk", 3));
  const options = preview("41000", "tecklab.dk", 1);
  assert.throws(() => render(options, {}, "https://evil.example/login?t=abc"));
});

const routes = {
  certificates: "/tmp/teck-commerce-test",
  store: "http://127.0.0.1:3800",
  admin: "http://127.0.0.1:3801",
  customer: "https://127.0.0.1:4820",
  staff: "https://127.0.0.1:4821",
  auth: "https://127.0.0.1:4822",
  payment: "https://127.0.0.1:4823",
};
const dashboard = "https://localhost:17000/login?t=fixture";

test("the public entry only redirects to its assigned dashboard and keeps the token private", () => {
  const config = render(preview("41000", "tecklab.dk", 2), routes, dashboard);
  assert.match(config, /entry-41000\.sock.*slot-2\.sock/);
  assert.match(config, /redir https:\/\/aspire-2\.tecklab\.dk\/__preview\/login 302/);
  assert.doesNotMatch(config, /-1\.tecklab|tls_insecure_skip_verify/);
  assert.deepEqual(
    config.split("\n").filter((line) => line.includes("fixture")),
    ["   rewrite /__preview/login /login?t=fixture"],
  );
  assert.doesNotMatch(config, /reverse_proxy unix/);
  assert.deepEqual(config.match(/^https:\/\/[^ ]+/gm), ["https://auth-2.tecklab.dk"]);
  assert.match(config, /bind 127\.0\.0\.3/);
  assert.match(config, /handle \/c\/pay\/\*/);
  assert.match(config, /@enrollment path \/enroll \/enrolled/);
});

test("rejects foreign, insecure or malformed upstream data", () => {
  const options = preview("41000", "tecklab.dk", 1);
  for (const change of [
    { staff: "https://example.com:4821" },
    { auth: "http://localhost:4822" },
    { certificates: "/tmp/teck-commerce-test\ninclude /tmp/untrusted" },
    { store: "http://user@localhost:3800" },
  ])
    assert.throws(() => render(options, { ...routes, ...change }, dashboard));
  assert.throws(() => render(options, routes, "https://localhost:17000/"));
});

test("WARP uses an isolated private socket without public or legacy listeners", () => {
  const id = "0123456789abcdef";
  const config = render(preview("41000", "dev.tecklab.dk", id), routes, dashboard);
  assert.match(config, /bind unix\/\/run\/teck-preview\/warp-0123456789abcdef\.sock/);
  assert.match(config, /admin-api-0123456789abcdef\.dev\.tecklab\.dk/);
  assert.doesNotMatch(config, /slot-|entry-|bind 127|preview\.tecklab\.dk|tls_insecure/);
  assert.throws(() => preview("41000", "tecklab.dk", id));
  assert.throws(() => preview("41000", "dev.tecklab.dk", 1));
  assert.throws(() => preview("41000", "dev.tecklab.dk", "../evil"));
});
