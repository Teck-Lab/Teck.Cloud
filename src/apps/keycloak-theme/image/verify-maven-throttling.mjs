import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { link, lstat, mkdir, unlink, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { Agent, request as httpsRequest } from "node:https";
import { isAbsolute, join } from "node:path";
import { createInterface } from "node:readline";
import { pipeline } from "node:stream/promises";
import { fileURLToPath } from "node:url";
import { stripVTControlCharacters } from "node:util";

const repositoryRoot = fileURLToPath(new URL("../../../../", import.meta.url));
const dockerfile = "src/apps/keycloak-theme/image/Dockerfile";
const dockerSocket = "unix:///var/run/docker.sock";
const upstreamHost = "maven-central.storage-download.googleapis.com";
const cleanPom = "org/apache/maven/plugins/maven-clean-plugin/3.2.0/maven-clean-plugin-3.2.0.pom";
const cleanCoordinate = "org.apache.maven.plugins:maven-clean-plugin:pom:3.2.0";
const guavaName = "guava-33.7.2-jre.jar";
const guavaPath = `com/google/guava/guava/33.7.2-jre/${guavaName}`;
const guavaSha = "b530942257fb935f8b2cfaa5f8eb5bd59c555fd8e8d01b8ce98912e077ea606c";
const themeJar = "teck-keycloak-theme.jar";
const checksumLengths = new Map([
  ["md5", 32],
  ["sha1", 40],
  ["sha256", 64],
  ["sha512", 128],
]);
const modes = [
  "primary-ok",
  "maven-429",
  "maven-429",
  "guava-429",
  "maven-checksum",
  "guava-checksum",
  "both-429",
  "maven-403",
];
const endpoints = ["primary", "mirror"];
const resources = ["pom", "pomChecksum", "guava", "other"];
const statuses = ["ok200", "mismatch200", "forbidden403", "throttled429", "missing404"];
const runAbort = new AbortController();
const buildTimeout = 8 * 60 * 1000;

class ProofFailure extends Error {}

function requireProof(condition, reason) {
  if (!condition) throw new ProofFailure(reason);
}

function failureReason(error) {
  return error instanceof ProofFailure ? error.message : "unexpected-fixture-error";
}

function run(command, args, { timeout = 30_000, onLine, cleanup = false } = {}) {
  return new Promise((resolve) => {
    const child = spawn(command, args, {
      cwd: repositoryRoot,
      stdio: ["ignore", "pipe", "pipe"],
      detached: process.platform === "linux",
    });
    const result = { exit: null, signal: null, issue: null, stdout: "", stderr: "" };
    function stop(issue) {
      result.issue ??= issue;
      if (!child.pid) return;
      try {
        // Docker's CLI plugins are children in this private process group.
        if (process.platform === "linux") process.kill(-child.pid, "SIGKILL");
        else child.kill("SIGKILL");
      } catch (error) {
        if (error.code !== "ESRCH") result.issue = "process-termination-failed";
      }
    }
    const timer = setTimeout(() => stop("timeout"), timeout);
    const interrupted = () => stop("interrupted");
    if (!cleanup) {
      runAbort.signal.addEventListener("abort", interrupted, { once: true });
      if (runAbort.signal.aborted) interrupted();
    }
    for (const stream of ["stdout", "stderr"]) {
      if (onLine) {
        const lines = createInterface({ input: child[stream], crlfDelay: Infinity });
        lines.on("line", (line) => {
          if (line.length > 32_768) stop("output-limit");
          else onLine(stripVTControlCharacters(line));
        });
      } else {
        child[stream].setEncoding("utf8");
        child[stream].on("data", (text) => {
          if (result[stream].length + text.length > 32_768) stop("output-limit");
          else result[stream] += text;
        });
      }
    }
    child.once("error", () => {
      result.issue ??= "spawn-failed";
    });
    child.once("close", (exit, signal) => {
      clearTimeout(timer);
      runAbort.signal.removeEventListener("abort", interrupted);
      resolve({ ...result, exit, signal });
    });
  });
}

function succeeded(result) {
  return !result.issue && !result.signal && result.exit === 0;
}

async function checkDocker() {
  requireProof(process.platform === "linux", "linux-runner-required");
  requireProof(
    (!process.env.DOCKER_HOST || process.env.DOCKER_HOST === dockerSocket) &&
      (!process.env.DOCKER_CONTEXT || process.env.DOCKER_CONTEXT === "default"),
    "default-local-docker-context-required",
  );
  const context = await run("docker", ["context", "show"]);
  requireProof(succeeded(context), "docker-cli-or-context-unavailable");
  requireProof(context.stdout.trim() === "default", "default-local-docker-context-required");
  const endpoint = await run("docker", [
    "context",
    "inspect",
    "default",
    "--format",
    "{{.Endpoints.docker.Host}}",
  ]);
  requireProof(
    succeeded(endpoint) && endpoint.stdout.trim() === dockerSocket,
    "default-local-docker-socket-required",
  );
  const daemon = await run("docker", ["info", "--format", "{{.OSType}}"]);
  requireProof(
    succeeded(daemon) && daemon.stdout.trim() === "linux",
    "local-linux-daemon-unavailable",
  );
  const builder = await run("docker", ["buildx", "inspect", "default"]);
  requireProof(succeeded(builder), "default-buildx-builder-unavailable");
  const sections = builder.stdout.split(/^Nodes:[ \t]*$/m);
  requireProof(
    sections.length === 2 &&
      /^Name:[ \t]+default[ \t]*$/m.test(sections[0]) &&
      /^Driver:[ \t]+docker[ \t]*$/m.test(sections[0]) &&
      !/^Error:/m.test(builder.stdout),
    "default-docker-driver-builder-required",
  );
  const builderEndpoints = [...sections[1].matchAll(/^Endpoint:[ \t]+([^\r\n]+)$/gm)];
  requireProof(
    builderEndpoints.length === 1 &&
      ["default", dockerSocket].includes(builderEndpoints[0][1].trim()) &&
      /^Status:[ \t]+running[ \t]*$/m.test(sections[1]),
    "default-builder-is-not-one-running-local-node",
  );
}

function requestCounts() {
  return Object.fromEntries(
    endpoints.map((endpoint) => [
      endpoint,
      Object.fromEntries(
        resources.map((resource) => [
          resource,
          Object.fromEntries(["requests", ...statuses].map((key) => [key, 0])),
        ]),
      ),
    ]),
  );
}

function parseRequest(target) {
  // Match the raw target, not a URL parser's canonicalized pathname.
  const match =
    target?.length <= 2048 && /^\/(primary|mirror)\/maven2\/([A-Za-z0-9._+~/-]+)$/.exec(target);
  if (!match || match[0] !== target) return null;
  const [, endpoint, path] = match;
  const segments = path.split("/");
  if (
    segments.length < 3 ||
    !segments.every((segment) => /^[A-Za-z0-9_][A-Za-z0-9._+~-]*$/.test(segment))
  ) {
    return null;
  }
  const checksum = path.startsWith(`${cleanPom}.`)
    ? checksumLengths.get(path.slice(cleanPom.length + 1))
    : undefined;
  const resource =
    path === cleanPom ? "pom" : path === guavaPath ? "guava" : checksum ? "pomChecksum" : "other";
  return { endpoint, path, checksum, resource };
}

function injectedResponse(mode, { endpoint, resource, checksum }) {
  if (resource === "pom") {
    if (mode === "both-429" || (mode === "maven-429" && endpoint === "primary")) {
      return { status: "throttled429", code: 429, headers: { "Retry-After": "0" } };
    }
    if (mode === "maven-403" && endpoint === "primary") {
      return { status: "forbidden403", code: 403 };
    }
  }
  if (endpoint !== "primary") return null;
  if (mode === "maven-checksum" && resource === "pomChecksum") {
    return { status: "mismatch200", code: 200, body: `${"0".repeat(checksum)}\n` };
  }
  if (resource === "guava") {
    if (mode === "guava-429") {
      return { status: "throttled429", code: 429, headers: { "Retry-After": "0" } };
    }
    if (mode === "guava-checksum") {
      return { status: "mismatch200", code: 200, body: "fixture: invalid Guava bytes\n" };
    }
  }
  return null;
}

function fetchArtifact(path, method, agent, signal) {
  return new Promise((resolve, reject) => {
    // Fresh HTTPS request with no client headers, credentials, or redirect handling.
    const upstream = httpsRequest(
      {
        hostname: upstreamHost,
        path: `/maven2/${path}`,
        method,
        agent,
        signal,
        rejectUnauthorized: true,
      },
      resolve,
    );
    upstream.on("error", reject);
    upstream.end();
  });
}

async function listen(mode, evidence) {
  const agent = new Agent({ keepAlive: true, maxSockets: 32 });
  const closing = new AbortController();
  const pending = new Set();
  let requests = 0;
  const fail = (reason) => {
    evidence.fixtureIssue ??= reason;
  };

  async function handle(req, res) {
    const route = parseRequest(req.url);
    if (
      !route ||
      !["GET", "HEAD"].includes(req.method) ||
      req.headers["transfer-encoding"] !== undefined ||
      (req.headers["content-length"] !== undefined && req.headers["content-length"] !== "0")
    ) {
      fail("invalid-fixture-request");
      res.writeHead(400).end();
      return;
    }
    if (++requests > 20_000) {
      fail("fixture-request-limit");
      res.writeHead(503).end();
      return;
    }

    evidence.firstEndpoint ??= route.endpoint;
    const counts = evidence.requests[route.endpoint][route.resource];
    counts.requests++;
    let completedStatus;
    // HEAD is allowed, but only completed GETs count as artifact or injected-fault evidence.
    res.once("finish", () => {
      if (req.method === "GET" && completedStatus) counts[completedStatus]++;
    });
    const injected = injectedResponse(mode, route);
    if (injected) {
      completedStatus = injected.status;
      res.writeHead(injected.code, injected.headers ?? {}).end(injected.body);
      return;
    }

    const deadline = AbortSignal.timeout(30_000);
    const signal = AbortSignal.any([deadline, closing.signal]);
    try {
      const upstream = await fetchArtifact(route.path, req.method, agent, signal);
      if (upstream.statusCode === 404 && route.resource !== "pom" && route.resource !== "guava") {
        upstream.destroy();
        completedStatus = "missing404";
        res.writeHead(404).end();
        return;
      }
      if (
        upstream.statusCode !== 200 ||
        (upstream.headers["content-encoding"] &&
          upstream.headers["content-encoding"] !== "identity")
      ) {
        upstream.destroy();
        fail(
          upstream.statusCode >= 300 && upstream.statusCode < 400
            ? "upstream-redirect-not-allowed"
            : "unexpected-upstream-response",
        );
        res.writeHead(502).end();
        return;
      }
      completedStatus = "ok200";
      // Do not copy upstream headers (in particular, implicit POM checksum headers).
      res.writeHead(200);
      await pipeline(upstream, res, { signal });
    } catch {
      if (closing.signal.aborted) return;
      fail(deadline.aborted ? "upstream-request-timeout" : "upstream-transfer-failed");
      if (res.headersSent) res.destroy();
      else res.writeHead(502).end();
    }
  }

  const server = createServer({ headersTimeout: 30_000, requestTimeout: 30_000 }, (req, res) => {
    const handling = handle(req, res);
    pending.add(handling);
    handling
      .catch(() => {
        fail("fixture-response-failed");
        res.destroy();
      })
      .finally(() => pending.delete(handling));
  });
  server.on("clientError", (_error, socket) => {
    fail("invalid-fixture-http");
    socket.destroy();
  });
  try {
    await new Promise((resolve, reject) => {
      server.once("error", reject);
      server.listen(0, "127.0.0.1", resolve);
    });
  } catch {
    agent.destroy();
    throw new ProofFailure("loopback-listener-unavailable");
  }
  server.on("error", () => fail("loopback-listener-error"));

  return {
    port: server.address().port,
    async close() {
      if (pending.size) fail("incomplete-fixture-request");
      closing.abort();
      agent.destroy();
      await new Promise((resolve) => {
        server.close(resolve);
        server.closeAllConnections();
      });
      await Promise.allSettled(pending);
    },
  };
}

function buildTrace(port) {
  let resolverStep;
  let keycloakStep;
  const trace = {
    resolverFailed: false,
    resolverDone: false,
    keycloakDone: false,
    entitlementDenied: false,
    mavenFallbacks: 0,
    guavaFallbacks: 0,
    primary429: false,
    mirror429: false,
    primary403: false,
    pomChecksum: false,
    guavaChecksum: false,
  };
  const transferPrefix = `Could not transfer artifact ${cleanCoordinate} from/to `;
  const primaryUrl = `(http://127.0.0.1:${port}/primary/maven2): `;
  const mirrorUrl = `(http://127.0.0.1:${port}/mirror/maven2): `;
  const checksumMismatch =
    /^Checksum validation failed, expected '0{32,128}'(?: \([A-Z_]+\))? but is actually '[0-9a-f]{32,128}'/i;
  const guavaMismatch = /^(?:[^\s]+\/)?guava-33\.7\.2-jre\.jar: FAILED$/;

  function onLine(line) {
    if (
      /\bnetwork\.host\b.*(?:not allowed|not enabled|denied|forbidden|not supported)/i.test(line)
    ) {
      trace.entitlementDenied = true;
    }
    const step = /^#(\d+) (.+)$/.exec(line);
    if (!step) return;
    const [, id, content] = step;
    if (/^\[theme \d+\/\d+\] RUN .*\bsh \.\/image\/resolve-theme-artifacts\.sh\b/.test(content)) {
      resolverStep = id;
    }
    if (/^\[keycloak-build \d+\/\d+\] RUN \/opt\/keycloak\/bin\/kc\.sh build\b/.test(content)) {
      keycloakStep = id;
    }
    if (id === keycloakStep && /^DONE\b/.test(content)) trace.keycloakDone = true;
    if (id !== resolverStep) return;
    if (/^DONE\b/.test(content)) trace.resolverDone = true;
    if (/^ERROR: .*did not complete successfully: exit code: [1-9][0-9]*\b/.test(content)) {
      trace.resolverFailed = true;
    }
    const message = /^\d+(?:\.\d+)? +(.+)$/.exec(content)?.[1].trim();
    if (!message) return;
    if (message === "Maven Central throttled; trying Central mirror") trace.mavenFallbacks++;
    if (message === "Maven Central throttled Guava; trying Central mirror") trace.guavaFallbacks++;
    if (guavaMismatch.test(message)) trace.guavaChecksum = true;
    // Require a terminal Maven artifact transfer error, not a download progress line or warning.
    if (!message.startsWith("[ERROR] ")) return;
    const at = message.indexOf(transferPrefix);
    if (at === -1) return;
    const transfer = message.slice(at + transferPrefix.length);
    const primary = transfer.indexOf(primaryUrl);
    const mirror = transfer.indexOf(mirrorUrl);
    const repositoryId = /^\S+ $/;
    if (primary > 0 && repositoryId.test(transfer.slice(0, primary))) {
      const reason = transfer.slice(primary + primaryUrl.length);
      if (/^status code: 429\b/.test(reason)) trace.primary429 = true;
      if (/^status code: 403\b/.test(reason)) trace.primary403 = true;
      if (checksumMismatch.test(reason)) trace.pomChecksum = true;
    }
    if (
      trace.mavenFallbacks === 1 &&
      mirror > 0 &&
      repositoryId.test(transfer.slice(0, mirror)) &&
      /^status code: 429\b/.test(transfer.slice(mirror + mirrorUrl.length))
    ) {
      trace.mirror429 = true;
    }
  }

  return { trace, onLine };
}

async function inspectImage(tag, cleanup = false) {
  const result = await run("docker", ["image", "inspect", "--format", "{{.Id}}", tag], { cleanup });
  const id = result.stdout.trim();
  if (succeeded(result) && /^sha256:[0-9a-f]{64}$/.test(id)) return id;
  if (
    !result.issue &&
    !result.signal &&
    result.exit === 1 &&
    !id &&
    ["Error", "Error response from daemon"].some((prefix) =>
      ["image", "object"].some(
        (kind) => result.stderr.trim() === `${prefix}: No such ${kind}: ${tag}`,
      ),
    )
  ) {
    return null;
  }
  throw new ProofFailure("docker-image-inspect-failed");
}

async function verifyImage(tag, name, finalImage) {
  const check = finalImage
    ? `test -s /opt/keycloak/providers/${themeJar}`
    : `test -s /source/src/apps/keycloak-theme/dist_keycloak/${themeJar} && ` +
      `printf '%s\\n' '${guavaSha}  /source/${guavaName}' | sha256sum --check`;
  const result = await run("docker", [
    "run",
    "--rm",
    "--pull=never",
    "--network=none",
    "--name",
    name,
    "--entrypoint",
    "/bin/bash",
    tag,
    "-c",
    check,
  ]);
  if (result.issue || result.signal) {
    const removed = await run("docker", ["container", "rm", "-f", name], { cleanup: true });
    requireProof(
      succeeded(removed) ||
        (!removed.issue &&
          !removed.signal &&
          removed.exit === 1 &&
          removed.stderr.trim() === `Error response from daemon: No such container: ${name}`),
      "fixture-container-cleanup-failed",
    );
  }
  requireProof(
    succeeded(result),
    finalImage ? "final-theme-jar-unverified" : "theme-outputs-unverified",
  );
}

function assertScenario(evidence, build, trace) {
  const { mode, requests, imageId } = evidence;
  const { primary, mirror } = requests;
  const mirrorTraffic = resources.reduce((total, resource) => total + mirror[resource].requests, 0);
  const finalImage = mode === "maven-429";
  const positive = finalImage || mode === "primary-ok" || mode === "guava-429";
  requireProof(!build.issue, `docker-build-${build.issue}`);
  requireProof(!build.signal && build.exit !== null, "docker-build-terminated");
  requireProof(!trace.entitlementDenied, "buildkit-host-network-entitlement-denied");
  requireProof(!evidence.fixtureIssue, evidence.fixtureIssue);
  requireProof(
    evidence.firstEndpoint === "primary",
    "buildkit-loopback-primary-traffic-not-observed",
  );

  if (positive) {
    requireProof(succeeded(build) && trace.resolverDone, "resolver-build-did-not-succeed");
    requireProof(imageId, "docker-load-did-not-produce-local-image");
    requireProof(!finalImage || trace.keycloakDone, "optimized-keycloak-build-not-observed");
  } else {
    requireProof(build.exit > 0 && trace.resolverFailed, "expected-nonzero-resolver-step-exit");
    requireProof(imageId === null, "negative-build-loaded-an-image");
  }

  const expectMavenFallback = finalImage || mode === "both-429";
  requireProof(trace.mavenFallbacks === Number(expectMavenFallback), "wrong-maven-fallback-count");
  requireProof(trace.guavaFallbacks === Number(mode === "guava-429"), "wrong-guava-fallback-count");
  if (!expectMavenFallback && mode !== "guava-429") {
    requireProof(mirrorTraffic === 0, "unexpected-mirror-traffic");
  }

  switch (mode) {
    case "primary-ok":
      requireProof(
        primary.pom.ok200 > 0 && primary.guava.ok200 > 0,
        "primary-artifacts-not-observed",
      );
      break;
    case "maven-429":
      requireProof(
        primary.pom.throttled429 > 0 && mirror.pom.ok200 > 0 && mirror.guava.ok200 > 0,
        "maven-recovery-requests-not-observed",
      );
      break;
    case "guava-429":
      requireProof(
        primary.pom.ok200 > 0 && primary.guava.throttled429 > 0 && mirror.guava.ok200 > 0,
        "guava-recovery-requests-not-observed",
      );
      requireProof(mirrorTraffic === mirror.guava.requests, "unexpected-mirror-maven-traffic");
      break;
    case "maven-checksum":
      requireProof(
        primary.pom.ok200 > 0 && primary.pomChecksum.mismatch200 > 0,
        "maven-checksum-fault-not-observed",
      );
      requireProof(trace.pomChecksum, "exact-maven-pom-checksum-diagnostic-not-observed");
      break;
    case "guava-checksum":
      requireProof(
        primary.pom.ok200 > 0 && primary.guava.mismatch200 > 0,
        "guava-checksum-fault-not-observed",
      );
      requireProof(trace.guavaChecksum, "exact-guava-sha256-diagnostic-not-observed");
      break;
    case "both-429":
      requireProof(
        primary.pom.throttled429 > 0 && mirror.pom.throttled429 > 0,
        "both-pom-throttles-not-observed",
      );
      requireProof(trace.mirror429, "exact-terminal-mirror-pom-429-diagnostic-not-observed");
      break;
    case "maven-403":
      requireProof(primary.pom.forbidden403 > 0, "primary-pom-403-not-observed");
      requireProof(trace.primary403, "exact-primary-pom-403-diagnostic-not-observed");
      break;
  }
}

async function scenario(evidence) {
  const finalImage = evidence.mode === "maven-429";
  const name = `maven-proof-${randomUUID()}`;
  const tag = `localhost/teck/keycloak:${name}`;
  let fixture;
  let ownsTag = false;
  try {
    requireProof((await inspectImage(tag)) === null, "fixture-tag-already-present");
    ownsTag = true;
    fixture = await listen(evidence.mode, evidence);
    const { trace, onLine } = buildTrace(fixture.port);
    const args = [
      "buildx",
      "build",
      "--builder",
      "default",
      "--network=host",
      "--allow",
      "network.host",
      "--load",
      "--no-cache-filter",
      finalImage ? "theme,keycloak-build" : "theme",
      "--progress=plain",
      "--build-arg",
      `TECK_TEST_MAVEN_PORT=${fixture.port}`,
      "-f",
      dockerfile,
      "-t",
      tag,
      ...(finalImage ? [] : ["--target", "theme"]),
      ".",
    ];
    const build = await run("docker", args, { timeout: buildTimeout, onLine });
    evidence.buildExit = build.exit;
    evidence.buildIssue = build.issue ?? (build.signal ? "terminated" : null);
    evidence.diagnostics = trace;
    await fixture.close();
    fixture = undefined;
    evidence.imageId = await inspectImage(tag, true);
    assertScenario(evidence, build, trace);
    if (evidence.imageId) {
      await verifyImage(tag, name, finalImage);
      evidence.imageContentsVerified = true;
    }
    evidence.result = "pass";
  } catch (error) {
    evidence.result = "fail";
    evidence.failure = failureReason(error);
  } finally {
    try {
      if (fixture) await fixture.close();
    } finally {
      if (ownsTag) {
        try {
          if (await inspectImage(tag, true)) {
            const removed = await run("docker", ["image", "rm", "--no-prune", tag], {
              cleanup: true,
            });
            requireProof(succeeded(removed), "fixture-image-untag-failed");
          }
        } catch (error) {
          evidence.result = "fail";
          evidence.cleanupFailure = failureReason(error);
        }
      }
    }
  }
}

async function writeFreshProof(proofDir, proofPath, proof) {
  // Publish only a complete JSON file and never replace prior evidence.
  const pendingProof = join(proofDir, `.proof-${randomUUID()}.tmp`);
  let writeFailed = false;
  try {
    await writeFile(pendingProof, `${JSON.stringify(proof)}\n`, { flag: "wx", mode: 0o600 });
    await link(pendingProof, proofPath);
  } catch {
    writeFailed = true;
  }
  await unlink(pendingProof).catch((error) => {
    if (error.code !== "ENOENT") throw new ProofFailure("cannot-remove-proof-scratch-file");
  });
  if (writeFailed) throw new ProofFailure("cannot-write-fresh-proof-json");
}

async function main() {
  const proofDir = process.env.TECK_MAVEN_PROOF_DIR;
  requireProof(proofDir && isAbsolute(proofDir), "TECK_MAVEN_PROOF_DIR must be an absolute path");
  await mkdir(proofDir, { recursive: true, mode: 0o700 });
  requireProof((await lstat(proofDir)).isDirectory(), "proof-directory-must-not-be-a-symlink");
  const proofPath = join(proofDir, "proof.json");
  try {
    await lstat(proofPath);
    throw new ProofFailure("proof-json-already-present");
  } catch (error) {
    if (error.code !== "ENOENT") throw error;
  }
  const proof = {
    checkoutSha: null,
    runAttempt: null,
    result: "fail",
    recoveryPrimary429s: 0,
    attempts: modes.map((mode, index) => ({
      attempt: index + 1,
      mode,
      result: "not-run",
      requests: requestCounts(),
      firstEndpoint: null,
      fixtureIssue: null,
      buildExit: null,
      buildIssue: null,
      diagnostics: null,
      imageId: null,
      imageContentsVerified: false,
    })),
  };
  const interrupt = () => runAbort.abort();
  process.on("SIGINT", interrupt);
  process.on("SIGTERM", interrupt);
  try {
    const source = await run("git", ["rev-parse", "--verify", "HEAD"]);
    requireProof(
      succeeded(source) && /^[0-9a-f]{40}$/.test(source.stdout.trim()),
      "checkout-sha-unavailable",
    );
    proof.checkoutSha = source.stdout.trim();
    const attempt = process.env.GITHUB_RUN_ATTEMPT ?? "1";
    requireProof(/^[1-9][0-9]{0,8}$/.test(attempt), "invalid-github-run-attempt");
    proof.runAttempt = Number(attempt);
    await checkDocker();
    for (const evidence of proof.attempts) {
      requireProof(!runAbort.signal.aborted, "interrupted");
      await scenario(evidence);
      if (evidence.mode === "maven-429") {
        proof.recoveryPrimary429s += evidence.requests.primary.pom.throttled429;
      }
      const detail = evidence.failure ?? evidence.cleanupFailure;
      console.log(
        `${evidence.attempt}/${modes.length} ${evidence.mode}: ${evidence.result}${detail ? ` (${detail})` : ""}`,
      );
    }
    requireProof(!runAbort.signal.aborted, "interrupted");
    requireProof(
      proof.attempts.every(({ result }) => result === "pass"),
      "one-or-more-scenarios-failed",
    );
    requireProof(proof.recoveryPrimary429s >= 2, "insufficient-recovery-primary-429s");
    proof.result = "pass";
  } catch (error) {
    proof.failure = failureReason(error);
    console.error(`Maven proof failed: ${proof.failure}`);
  } finally {
    process.off("SIGINT", interrupt);
    process.off("SIGTERM", interrupt);
    await writeFreshProof(proofDir, proofPath, proof);
  }
  return proof.result === "pass" ? 0 : 1;
}

try {
  process.exitCode = await main();
} catch (error) {
  console.error(failureReason(error));
  process.exitCode = 1;
}
