import assert from "node:assert/strict";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import {
  launchEnvironment,
  preview,
  previewCertDirs,
  previewCertificateDirectory,
  render,
} from "./aspire-preview.mjs";

test("Linux preview children trust .NET development certificates alongside existing roots", () => {
  const home = "/home/agent";
  const trust = `${home}/.aspnet/dev-certs/trust`;
  assert.equal(previewCertDirs(home), `${trust}:/etc/ssl/certs`);
  assert.equal(previewCertDirs(home, ""), `${trust}:/etc/ssl/certs`);
  const custom = `${trust}:/custom/roots:/etc/ssl/certs`;
  assert.equal(previewCertDirs(home, "/custom/roots:/etc/ssl/certs"), custom);
  assert.equal(previewCertDirs(home, custom), custom);
});

test("preview certificate paths stay direct children of the temporary root", () => {
  const root = "/tmp/commerce-root";
  const valid = join(root, "teck-commerce-test");
  assert.equal(previewCertificateDirectory(valid, root), valid);
  assert.equal(
    previewCertificateDirectory(
      join("/tmp/commerce root", "teck-commerce-test"),
      "/tmp/commerce root",
    ),
    "/tmp/commerce root/teck-commerce-test",
  );
  for (const [invalid, testRoot] of [
    [`${valid}\ninclude /tmp/untrusted`, root],
    [join(root, "sub", "teck-commerce-test"), root],
    [join(root, "teck-commerce-../escape"), root],
    [join("/tmp/other", "teck-commerce-test"), root],
    [join("/tmp/commerce`root", "teck-commerce-test"), "/tmp/commerce`root"],
    [join("/tmp/commerce{$ROOT}", "teck-commerce-test"), "/tmp/commerce{$ROOT}"],
    [join("/tmp/commerce{root}", "teck-commerce-test"), "/tmp/commerce{root}"],
  ]) {
    assert.throws(
      () => previewCertificateDirectory(invalid, testRoot),
      /Invalid preview certificate path/,
    );
  }
});

test("managed launch uses only the supervisor's staff MFA mode", () => {
  const inherited = { PATH: "/bin", Commerce__RequireMfa: "true" };
  const passwordOnly = launchEnvironment({ requireMfa: false }, inherited);
  assert.equal(passwordOnly.PATH, "/bin");
  assert.ok(!("Commerce__RequireMfa" in passwordOnly));
  assert.equal(launchEnvironment({ requireMfa: true }, inherited).Commerce__RequireMfa, "true");
  assert.equal(launchEnvironment(undefined, inherited).Commerce__RequireMfa, "true");
});

test("only dynamic WARP run IDs and real worker ports are accepted", () => {
  const id = "0123456789abcdef";
  const options = preview("41000", "dev.tecklab.dk", id);
  assert.equal(options.id, id);
  assert.equal(options.port, "41000");
  assert.equal(options.host("admin"), `admin-${id}.dev.tecklab.dk`);
  assert.equal(preview("41000", "dev.tecklab.dk", "0000000000000000").id, "0000000000000000");

  for (const badPort of ["41000/../../", "0", "09999", "65536"]) {
    assert.throws(() => preview(badPort, "dev.tecklab.dk", id));
  }
  for (const numbered of ["1", "2", "3", 1, 2]) {
    assert.throws(() => preview("41000", "dev.tecklab.dk", numbered));
  }
  for (const malformed of ["0123456789ABCDEF", "0123456789abcde", "../evil", "", undefined]) {
    assert.throws(() => preview("41000", "dev.tecklab.dk", malformed));
  }
  assert.throws(() => preview("41000", "tecklab.dk", id));
  assert.throws(() => preview("41000", "evil.example", id));
});

const routes = {
  certificates: join(tmpdir(), "teck-commerce-test"),
  store: "http://127.0.0.1:3800",
  admin: "http://127.0.0.1:3801",
  customer: "https://127.0.0.1:4820",
  staff: "https://127.0.0.1:4821",
  auth: "https://127.0.0.1:4822",
  payment: "https://127.0.0.1:4823",
};
const dashboard = "https://localhost:17000/login?t=fixture";
const id = "0123456789abcdef";

test("preview certificate paths with spaces render as one literal Caddy argument", () => {
  const original = process.env.TMPDIR;
  process.env.TMPDIR = "/tmp/commerce root with space";
  try {
    const config = render(
      preview("41000", "dev.tecklab.dk", id),
      { ...routes, certificates: join(process.env.TMPDIR, "teck-commerce-test") },
      dashboard,
    );
    assert.match(
      config,
      /tls_trust_pool file `\/tmp\/commerce root with space\/teck-commerce-test\/ca\.crt`/,
    );
  } finally {
    if (original === undefined) delete process.env.TMPDIR;
    else process.env.TMPDIR = original;
  }
});

test("the private WARP router keeps the dashboard token private without legacy listeners", () => {
  const config = render(preview("41000", "dev.tecklab.dk", id), routes, dashboard);
  assert.match(config, /bind unix\/\/run\/teck-preview\/warp-0123456789abcdef\.sock/);
  assert.match(config, /admin-api-0123456789abcdef\.dev\.tecklab\.dk/);
  assert.doesNotMatch(
    config,
    /slot-|entry-|bind 127|preview\.tecklab\.dk|tls_insecure|preview\.crt|@open/,
  );
  assert.deepEqual(
    config.split("\n").filter((line) => line.includes("fixture")),
    ["   rewrite /__preview/login /login?t=fixture"],
  );
  assert.doesNotMatch(config, /reverse_proxy unix/);
  assert.match(config, /handle \/c\/pay\/\*/);
  assert.match(config, /@enrollment path \/enroll \/enrolled/);
});

test("rejects foreign, insecure or malformed upstream data", () => {
  const options = preview("41000", "dev.tecklab.dk", id);
  for (const change of [
    { staff: "https://example.com:4821" },
    { auth: "http://localhost:4822" },
    { certificates: "/tmp/teck-commerce-test\ninclude /tmp/untrusted" },
    { certificates: "/tmp/commerce{$ROOT}/teck-commerce-test" },
    { store: "http://user@localhost:3800" },
  ])
    assert.throws(() => render(options, { ...routes, ...change }, dashboard));
  assert.throws(() => render(options, routes, "https://localhost:17000/"));
});
