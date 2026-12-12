import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
  evaluateVendorCandidates,
  main,
  VendorCandidateError,
} from "./check-keycloak-vendor-candidates.mjs";

const scriptPath = fileURLToPath(
  new URL("./check-keycloak-vendor-candidates.mjs", import.meta.url),
);
const repositoryRoot = fileURLToPath(new URL("..", import.meta.url));
const runtime = JSON.parse(
  fs.readFileSync(
    new URL("../src/aspire/Teck.Cloud.AppHost/Identity/runtime.json", import.meta.url),
    "utf8",
  ),
);
const baseImage = runtime.baseImage;
const pinnedDigest = baseImage.slice(baseImage.lastIndexOf("@") + 1);
const reference = baseImage.slice(0, baseImage.lastIndexOf("@"));
const pinnedTag = reference.slice(reference.lastIndexOf(":") + 1);
const release = pinnedTag.slice(0, pinnedTag.indexOf("-"));
const [major, minor] = release.split(".");
const aliasNames = ["latest", `${major}.${minor}`, release, pinnedTag];
const tagLimit = 12;
const candidateDigest = `sha256:${"a".repeat(64)}`;
const otherDigest = `sha256:${"b".repeat(64)}`;
const eventSha = "1".repeat(40);
const checkout = "2".repeat(40);
const headSha = spawnSync("git", ["rev-parse", "HEAD"], {
  cwd: repositoryRoot,
  encoding: "utf8",
}).stdout.trim();
const quayTagsUrl =
  "https://quay.io/api/v1/repository/keycloak/keycloak/tag/?onlyActiveTags=true&limit=12&page=1";

function stableTags(digests = {}) {
  return aliasNames.map((name) => ({ name, manifest_digest: digests[name] ?? pinnedDigest }));
}

function captureStdout() {
  const chunks = [];
  return {
    stdout: { write: (chunk) => chunks.push(String(chunk)) },
    output: () => chunks.join(""),
  };
}

function assertAliasError(tags, message) {
  assert.throws(
    () => evaluateVendorCandidates({ tags, baseImage, eventSha, checkout }),
    (error) => error instanceof VendorCandidateError && error.message.includes(message),
  );
}

function fetchStub({ status = 200, body = { tags: stableTags() } } = {}) {
  const text = typeof body === "string" ? body : JSON.stringify(body);
  return async () => ({ status, text: async () => text });
}

function writeFetchPreload(t, source) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), "keycloak-vendor-candidates-"));
  t.after(() => fs.rmSync(directory, { recursive: true, force: true }));
  const preload = path.join(directory, "quay-fetch-stub.mjs");
  fs.writeFileSync(preload, source);
  return pathToFileURL(preload).href;
}

function preloadSource({ status = 200, body = { tags: stableTags() } } = {}) {
  const text = typeof body === "string" ? body : JSON.stringify(body);
  return `globalThis.fetch = async () =>
  new Response(${JSON.stringify(text)}, { status: ${status} });
`;
}

function throwingPreloadSource() {
  return `globalThis.fetch = async () => {
  throw new Error("network unavailable in test");
};
`;
}

function runCli(preload, environment = {}) {
  return spawnSync(process.execPath, ["--import", preload, scriptPath], {
    cwd: repositoryRoot,
    env: { ...process.env, ...environment },
    encoding: "utf8",
    timeout: 60_000,
  });
}

test("reports no-change when every stable alias keeps the pinned digest", () => {
  const tags = [...stableTags(), { name: "nightly", manifest_digest: otherDigest }];
  const result = evaluateVendorCandidates({ tags, baseImage, eventSha, checkout });
  assert.equal(result.classification, "no-change");
  assert.deepEqual(
    result.aliases,
    aliasNames.map((name) => ({ name, digest: pinnedDigest, changed: false })),
  );
  assert.equal(result.eventSha, eventSha);
  assert.equal(result.checkout, checkout);
  assert.deepEqual(Object.keys(result).sort(), [
    "aliases",
    "checkout",
    "classification",
    "eventSha",
  ]);
});

test("reports candidate when a stable alias moves and marks only the changed aliases", () => {
  const tags = stableTags({ [pinnedTag]: candidateDigest, latest: otherDigest });
  const result = evaluateVendorCandidates({ tags, baseImage, eventSha, checkout });
  assert.equal(result.classification, "candidate");
  assert.deepEqual(
    result.aliases.map((alias) => [alias.name, alias.digest, alias.changed]),
    aliasNames.map((name) => [
      name,
      name === pinnedTag ? candidateDigest : name === "latest" ? otherDigest : pinnedDigest,
      name === pinnedTag || name === "latest",
    ]),
  );
});

test("fails closed when a required stable alias is missing", () => {
  for (const missing of aliasNames) {
    assertAliasError(
      stableTags().filter((tag) => tag.name !== missing),
      `Quay tag alias ${missing} is missing`,
    );
  }
});

test("fails closed when a required stable alias appears more than once", () => {
  for (const name of aliasNames) {
    for (const digest of [pinnedDigest, candidateDigest]) {
      assertAliasError(
        [...stableTags(), { name, manifest_digest: digest }],
        "appears more than once",
      );
    }
  }
});

test("fails closed on malformed or absent stable alias digests", () => {
  for (const name of aliasNames) {
    for (const digest of [`sha256:${"A".repeat(64)}`, "sha256:abc", "", undefined]) {
      const tags = stableTags().map((tag) =>
        tag.name === name ? { name, manifest_digest: digest } : tag,
      );
      assertAliasError(tags, `Quay tag alias ${name} has a malformed manifest digest`);
    }
  }
});

test("fails closed on malformed pinned base image references", () => {
  const tags = stableTags();
  for (const value of [
    undefined,
    "",
    "quay.io/keycloak/keycloak:26.8.2-4",
    `quay.io/keycloak/keycloak:26.8.2-4@sha256:${"A".repeat(64)}`,
    `quay.io/keycloak/keycloak:26.8.2-4@sha256:${"a".repeat(63)}`,
    `quay.io/keycloak/keycloak:latest@sha256:${"a".repeat(64)}`,
    `quay.io/keycloak/keycloak:${release}@sha256:${"a".repeat(64)}`,
    `quay.io/keycloak/keycloak@sha256:${"a".repeat(64)}`,
  ]) {
    assert.throws(
      () => evaluateVendorCandidates({ tags, baseImage: value, eventSha, checkout }),
      VendorCandidateError,
    );
  }
});

test("fails closed on malformed Quay tag arrays and entries", () => {
  for (const tags of [
    undefined,
    null,
    {},
    "tags",
    [null],
    [[]],
    [{ name: "" }],
    [{ manifest_digest: pinnedDigest }],
    [{ name: "latest" }, "nightly"],
  ]) {
    assert.throws(
      () => evaluateVendorCandidates({ tags, baseImage, eventSha, checkout }),
      VendorCandidateError,
    );
  }
  assert.throws(() => evaluateVendorCandidates(null), VendorCandidateError);
});

test("fails closed on event and checkout SHAs that are not 40 lowercase hex", () => {
  for (const value of [
    undefined,
    "",
    "1".repeat(39),
    "1".repeat(41),
    "A".repeat(40),
    "g".repeat(40),
    42,
  ]) {
    assert.throws(
      () => evaluateVendorCandidates({ tags: stableTags(), baseImage, eventSha: value, checkout }),
      VendorCandidateError,
    );
    assert.throws(
      () => evaluateVendorCandidates({ tags: stableTags(), baseImage, eventSha, checkout: value }),
      VendorCandidateError,
    );
  }
});

test("queries the bounded Quay endpoint and prints only bounded identifiers", async () => {
  const captured = captureStdout();
  const requests = [];
  const payload = { tags: [...stableTags(), { name: "nightly", manifest_digest: otherDigest }] };
  const exitCode = await main({
    fetchImpl: async (url, options) => {
      requests.push({ url, options });
      return { status: 200, text: async () => JSON.stringify(payload) };
    },
    env: { GITHUB_SHA: headSha },
    stdout: captured.stdout,
  });
  assert.equal(exitCode, 0);
  assert.equal(requests.length, 1);
  assert.equal(requests[0].url, quayTagsUrl);
  assert.ok(requests[0].options.signal instanceof AbortSignal);
  assert.equal(
    captured.output(),
    `Keycloak vendor candidates: no-change\neventSha=${headSha} checkout=${headSha} aliases=4 changed=0\n`,
  );
});

test("prints one bounded line per changed alias and no payload content", async () => {
  const captured = captureStdout();
  const tags = stableTags({ [pinnedTag]: candidateDigest, [release]: otherDigest });
  const exitCode = await main({
    fetchImpl: async () => ({
      status: 200,
      text: async () => JSON.stringify({ tags, ignored: "raw-payload-secret" }),
    }),
    env: { GITHUB_SHA: headSha },
    stdout: captured.stdout,
  });
  assert.equal(exitCode, 0);
  const lines = captured.output().trimEnd().split("\n");
  assert.deepEqual(lines, [
    "Keycloak vendor candidates: candidate",
    `eventSha=${headSha} checkout=${headSha} aliases=4 changed=2`,
    `name=${release} digest=${otherDigest}`,
    `name=${pinnedTag} digest=${candidateDigest}`,
  ]);
  assert.doesNotMatch(captured.output(), /raw-payload-secret|nightly|[{}"]/u);
});

test("fails closed with a safe reason on HTTP, transport, size, JSON and alias errors", async () => {
  const oversized = JSON.stringify({ tags: stableTags(), padding: "x".repeat(300 * 1024) });
  for (const [fetchImpl, reason] of [
    [fetchStub({ status: 503, body: "upstream unavailable" }), "Quay tag query returned HTTP 503"],
    [
      async () => {
        throw new Error("connect ECONNREFUSED 127.0.0.1");
      },
      "Quay tag query failed",
    ],
    [fetchStub({ body: "not json" }), "Quay tag response was not valid JSON"],
    [fetchStub({ body: [] }), "Quay tag response was not a JSON object"],
    [fetchStub({ body: { tags: "latest" } }), "Quay tag response has no tags array"],
    [
      fetchStub({
        body: {
          tags: [
            ...stableTags(),
            ...Array.from({ length: tagLimit - aliasNames.length + 1 }, (_, index) => ({
              name: `nightly-${index}`,
              manifest_digest: otherDigest,
            })),
          ],
        },
      }),
      "Quay tag response returned more than 12 tags",
    ],
    [fetchStub({ body: oversized }), "Quay tag response exceeded the size bound"],
    [
      async () => ({
        status: 200,
        text: async () => JSON.stringify({ tags: stableTags().slice(1) }),
      }),
      "Quay tag alias latest is missing",
    ],
  ]) {
    const captured = captureStdout();
    const exitCode = await main({
      fetchImpl,
      env: { GITHUB_SHA: headSha },
      stdout: captured.stdout,
    });
    assert.equal(exitCode, 2);
    assert.equal(captured.output(), `Keycloak vendor candidates: unavailable: ${reason}\n`);
  }
});

test("CLI exits 0 for no-change and candidate classifications with GITHUB_SHA", (t) => {
  const noChange = runCli(writeFetchPreload(t, preloadSource({ body: { tags: stableTags() } })), {
    GITHUB_SHA: headSha,
  });
  assert.equal(noChange.status, 0, noChange.stderr);
  assert.equal(
    noChange.stdout,
    `Keycloak vendor candidates: no-change\neventSha=${headSha} checkout=${headSha} aliases=4 changed=0\n`,
  );

  const candidate = runCli(
    writeFetchPreload(
      t,
      preloadSource({ body: { tags: stableTags({ [pinnedTag]: candidateDigest }) } }),
    ),
    { GITHUB_SHA: headSha },
  );
  assert.equal(candidate.status, 0, candidate.stderr);
  assert.equal(
    candidate.stdout,
    `Keycloak vendor candidates: candidate\neventSha=${headSha} checkout=${headSha} aliases=4 changed=1\nname=${pinnedTag} digest=${candidateDigest}\n`,
  );
});

test("CLI exits 2 with a safe reason when Quay is unavailable or malformed", (t) => {
  for (const [source, reason] of [
    [preloadSource({ status: 500, body: { tags: [] } }), "Quay tag query returned HTTP 500"],
    [throwingPreloadSource(), "Quay tag query failed"],
    [preloadSource({ body: "not json" }), "Quay tag response was not valid JSON"],
    [
      preloadSource({ body: { tags: stableTags().filter((tag) => tag.name !== "latest") } }),
      "Quay tag alias latest is missing",
    ],
  ]) {
    const result = runCli(writeFetchPreload(t, source), { GITHUB_SHA: headSha });
    assert.equal(result.status, 2, result.stderr);
    assert.equal(
      result.stdout,
      `Keycloak vendor candidates: unavailable: ${reason}\n`,
      result.stdout + result.stderr,
    );
    assert.equal(result.stderr, "");
  }
});

test("CLI falls back to git HEAD and rejects a malformed GITHUB_SHA before fetching", (t) => {
  const { GITHUB_SHA: _ignored, ...environment } = process.env;
  const fallback = spawnSync(
    process.execPath,
    ["--import", writeFetchPreload(t, preloadSource({ body: { tags: stableTags() } })), scriptPath],
    {
      cwd: repositoryRoot,
      env: { ...environment, GITHUB_SHA: "" },
      encoding: "utf8",
      timeout: 60_000,
    },
  );
  assert.equal(fallback.status, 0, fallback.stderr);
  const header = fallback.stdout.split("\n")[1];
  const match =
    /^eventSha=(?<sha>[0-9a-f]{40}) checkout=(?<checkout>[0-9a-f]{40}) aliases=4 changed=0$/u.exec(
      header,
    );
  assert.ok(match, fallback.stdout);
  assert.equal(match.groups.sha, match.groups.checkout);
  assert.equal(match.groups.checkout, headSha);

  const malformed = runCli(writeFetchPreload(t, throwingPreloadSource()), {
    GITHUB_SHA: "deadbeef",
  });
  assert.equal(malformed.status, 2);
  assert.equal(
    malformed.stdout,
    "Keycloak vendor candidates: unavailable: GITHUB_SHA is not a 40-character lowercase hexadecimal SHA\n",
  );
});

test("CLI rejects an event SHA that does not match the checked-out HEAD", (t) => {
  const mismatch = "1".repeat(40) === headSha ? "2".repeat(40) : "1".repeat(40);
  const result = runCli(writeFetchPreload(t, preloadSource({ body: { tags: stableTags() } })), {
    GITHUB_SHA: mismatch,
  });
  assert.equal(result.status, 2);
  assert.equal(
    result.stdout,
    "Keycloak vendor candidates: unavailable: event SHA does not match the checked-out HEAD\n",
  );
});
