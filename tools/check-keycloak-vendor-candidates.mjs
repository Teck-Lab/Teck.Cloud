import { spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const repositoryRoot = fileURLToPath(new URL("..", import.meta.url));
const runtimePath = path.join(
  repositoryRoot,
  "src",
  "aspire",
  "Teck.Cloud.AppHost",
  "Identity",
  "runtime.json",
);
const quayTagsUrl =
  "https://quay.io/api/v1/repository/keycloak/keycloak/tag/?onlyActiveTags=true&limit=12&page=1";
const tagLimit = 12;
const fetchTimeoutMs = 30_000;
const maximumResponseBytes = 256 * 1024;
const digestPattern = /^sha256:[0-9a-f]{64}$/u;
const commitPattern = /^[0-9a-f]{40}$/u;
const stableTagPattern =
  /^(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)-(?<build>0|[1-9]\d*)$/u;

export class VendorCandidateError extends Error {
  constructor(message) {
    super(message);
    this.name = "VendorCandidateError";
  }
}

function requireCommit(value, label) {
  if (typeof value !== "string" || !commitPattern.test(value)) {
    throw new VendorCandidateError(`${label} is not a 40-character lowercase hexadecimal SHA`);
  }
  return value;
}

function parsePinnedBaseImage(baseImage) {
  if (typeof baseImage !== "string" || baseImage.length === 0 || baseImage.length > 512) {
    throw new VendorCandidateError("pinned base image reference is not a bounded string");
  }
  const digestSeparator = baseImage.indexOf("@");
  if (digestSeparator <= 0 || digestSeparator !== baseImage.lastIndexOf("@")) {
    throw new VendorCandidateError("pinned base image reference is not digest-pinned");
  }
  const reference = baseImage.slice(0, digestSeparator);
  const digest = baseImage.slice(digestSeparator + 1);
  if (!digestPattern.test(digest)) {
    throw new VendorCandidateError("pinned base image digest is malformed");
  }
  const pathStart = reference.lastIndexOf("/");
  const tagSeparator = reference.indexOf(":", pathStart + 1);
  if (tagSeparator <= pathStart + 1) {
    throw new VendorCandidateError("pinned base image reference has no tag");
  }
  const tag = reference.slice(tagSeparator + 1);
  const match = tag.length <= 64 ? stableTagPattern.exec(tag) : null;
  if (match?.groups === undefined) {
    throw new VendorCandidateError("pinned base image tag is not <major>.<minor>.<patch>-<build>");
  }
  const { major, minor, patch, build } = match.groups;
  return {
    digest,
    aliases: [
      "latest",
      `${major}.${minor}`,
      `${major}.${minor}.${patch}`,
      `${major}.${minor}.${patch}-${build}`,
    ],
  };
}

export function evaluateVendorCandidates(options) {
  if (options === null || typeof options !== "object" || Array.isArray(options)) {
    throw new VendorCandidateError("vendor candidate input is missing");
  }
  const { tags, baseImage, eventSha, checkout } = options;
  const pinned = parsePinnedBaseImage(baseImage);
  const verifiedEventSha = requireCommit(eventSha, "event SHA");
  const verifiedCheckout = requireCommit(checkout, "checkout SHA");
  if (!Array.isArray(tags)) {
    throw new VendorCandidateError("Quay tag list is not an array");
  }
  const requiredNames = new Set(pinned.aliases);
  const digests = new Map();
  for (const tag of tags) {
    if (tag === null || typeof tag !== "object" || Array.isArray(tag)) {
      throw new VendorCandidateError("Quay tag entry is not an object");
    }
    if (typeof tag.name !== "string" || tag.name.length === 0 || tag.name.length > 128) {
      throw new VendorCandidateError("Quay tag entry name is malformed");
    }
    if (requiredNames.has(tag.name)) {
      if (digests.has(tag.name)) {
        throw new VendorCandidateError(`Quay tag alias ${tag.name} appears more than once`);
      }
      if (typeof tag.manifest_digest !== "string" || !digestPattern.test(tag.manifest_digest)) {
        throw new VendorCandidateError(
          `Quay tag alias ${tag.name} has a malformed manifest digest`,
        );
      }
      digests.set(tag.name, tag.manifest_digest);
    }
  }
  const aliases = pinned.aliases.map((name) => {
    const digest = digests.get(name);
    if (digest === undefined) {
      throw new VendorCandidateError(`Quay tag alias ${name} is missing`);
    }
    return { name, digest, changed: digest !== pinned.digest };
  });
  return {
    classification: aliases.some((alias) => alias.changed) ? "candidate" : "no-change",
    aliases,
    eventSha: verifiedEventSha,
    checkout: verifiedCheckout,
  };
}

function readPinnedBaseImage() {
  let raw;
  try {
    raw = fs.readFileSync(runtimePath, "utf8");
  } catch {
    throw new VendorCandidateError("identity runtime.json is unavailable");
  }
  let runtime;
  try {
    runtime = JSON.parse(raw);
  } catch {
    throw new VendorCandidateError("identity runtime.json is not valid JSON");
  }
  if (runtime === null || typeof runtime !== "object" || typeof runtime.baseImage !== "string") {
    throw new VendorCandidateError("identity runtime.json has no baseImage");
  }
  return runtime.baseImage;
}

function resolveShas(env, cwd) {
  const result = spawnSync("git", ["rev-parse", "HEAD"], {
    cwd,
    encoding: "utf8",
    timeout: 30_000,
    windowsHide: true,
  });
  if (result.error || result.status !== 0 || typeof result.stdout !== "string") {
    throw new VendorCandidateError("checkout SHA is unavailable");
  }
  const checkout = requireCommit(result.stdout.trim(), "checkout SHA");
  const fromEnvironment = env?.GITHUB_SHA;
  const eventSha =
    fromEnvironment !== undefined && fromEnvironment !== ""
      ? requireCommit(fromEnvironment, "GITHUB_SHA")
      : checkout;
  if (eventSha !== checkout) {
    throw new VendorCandidateError("event SHA does not match the checked-out HEAD");
  }
  return { eventSha, checkout };
}

async function fetchQuayTags(fetchImpl) {
  let response;
  try {
    response = await fetchImpl(quayTagsUrl, {
      headers: { accept: "application/json" },
      signal: AbortSignal.timeout(fetchTimeoutMs),
    });
  } catch {
    throw new VendorCandidateError("Quay tag query failed");
  }
  if (response === null || typeof response !== "object" || response.status !== 200) {
    const status = response?.status;
    throw new VendorCandidateError(
      Number.isInteger(status) && status >= 100 && status <= 599
        ? `Quay tag query returned HTTP ${status}`
        : "Quay tag query returned an unexpected status",
    );
  }
  let text;
  try {
    text = await response.text();
  } catch {
    throw new VendorCandidateError("Quay tag response could not be read");
  }
  if (typeof text !== "string" || Buffer.byteLength(text, "utf8") > maximumResponseBytes) {
    throw new VendorCandidateError("Quay tag response exceeded the size bound");
  }
  let payload;
  try {
    payload = JSON.parse(text);
  } catch {
    throw new VendorCandidateError("Quay tag response was not valid JSON");
  }
  if (payload === null || typeof payload !== "object" || Array.isArray(payload)) {
    throw new VendorCandidateError("Quay tag response was not a JSON object");
  }
  if (!Array.isArray(payload.tags)) {
    throw new VendorCandidateError("Quay tag response has no tags array");
  }
  if (payload.tags.length > tagLimit) {
    throw new VendorCandidateError(`Quay tag response returned more than ${tagLimit} tags`);
  }
  return payload.tags;
}

function formatResult(result) {
  const changed = result.aliases.filter((alias) => alias.changed);
  return `${[
    `Keycloak vendor candidates: ${result.classification}`,
    `eventSha=${result.eventSha} checkout=${result.checkout} aliases=${result.aliases.length} changed=${changed.length}`,
    ...changed.map((alias) => `name=${alias.name} digest=${alias.digest}`),
  ].join("\n")}\n`;
}

function safeReason(error) {
  const message =
    error instanceof VendorCandidateError ? error.message : "unexpected internal failure";
  const bounded = message
    .replace(/\p{Cc}+/gu, " ")
    .replace(/\s+/gu, " ")
    .trim()
    .slice(0, 200);
  return bounded.length > 0 ? bounded : "unexpected internal failure";
}

export async function main({
  fetchImpl = globalThis.fetch,
  env = process.env,
  cwd = process.cwd(),
  stdout = process.stdout,
} = {}) {
  try {
    const { eventSha, checkout } = resolveShas(env, cwd);
    const baseImage = readPinnedBaseImage();
    const tags = await fetchQuayTags(fetchImpl);
    const result = evaluateVendorCandidates({
      tags,
      baseImage,
      eventSha,
      checkout,
    });
    stdout.write(formatResult(result));
    return 0;
  } catch (error) {
    stdout.write(`Keycloak vendor candidates: unavailable: ${safeReason(error)}\n`);
    return 2;
  }
}

if (import.meta.main) {
  process.exitCode = await main();
}
