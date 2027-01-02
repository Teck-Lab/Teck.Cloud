import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  closeSync,
  constants,
  fstatSync,
  lstatSync,
  openSync,
  readdirSync,
  readFileSync,
  readlinkSync,
  realpathSync,
} from "node:fs";
import { join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const repositoryRoot = fileURLToPath(new URL("../../../../", import.meta.url));
const labelName = "org.teck.cloud.source-sha256";
const generatedDirectories = new Set([
  ".artifacts",
  ".nx",
  "bin",
  "coverage",
  "dist",
  "dist_keycloak",
  "keycloakify-dev-resources",
  "node_modules",
  "obj",
]);
const descriptorPath = "src/aspire/Teck.Cloud.AppHost/Identity/runtime.json";
const descriptor = JSON.parse(readFileSync(join(repositoryRoot, descriptorPath), "utf8"));

export function previewImage(image, environment = process.env) {
  if (!environment.TECK_PREVIEW_RUN) return image;
  if (!/^[a-f0-9]{16}$/.test(environment.TECK_PREVIEW_IMAGE ?? ""))
    throw new Error("Invalid preview image ID.");
  return `${image}-preview-${environment.TECK_PREVIEW_IMAGE}`;
}

descriptor.image = previewImage(descriptor.image);

export function fingerprintTree(root, paths) {
  const hash = createHash("sha256");
  const visit = (path, entry) => {
    if (entry.isDirectory()) {
      for (const child of readdirSync(path, { withFileTypes: true }).sort((a, b) =>
        a.name.localeCompare(b.name, "en"),
      )) {
        if (!generatedDirectories.has(child.name)) visit(join(path, child.name), child);
      }
      return;
    }
    hash.update(relative(root, path).replaceAll("\\", "/"));
    hash.update("\0");
    if (entry.isSymbolicLink()) {
      hash.update(readlinkSync(path));
    } else {
      if (!entry.isFile()) throw new Error(`Unsupported fingerprint input: ${path}`);
      const fd = openSync(path, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
      try {
        const opened = fstatSync(fd, { bigint: true });
        // The directory entry may be stale. Only read the descriptor if it still names this file.
        const current = lstatSync(path, { bigint: true });
        if (
          !opened.isFile() ||
          !current.isFile() ||
          opened.dev !== current.dev ||
          opened.ino !== current.ino
        ) {
          throw new Error(`Fingerprint input changed: ${path}`);
        }
        hash.update(readFileSync(fd));
      } finally {
        closeSync(fd);
      }
    }
    hash.update("\0");
  };
  for (const input of [...paths].sort()) {
    const path = join(root, input);
    visit(path, lstatSync(path));
  }
  return hash.digest("hex");
}

export function imageSourceFingerprint(root = repositoryRoot) {
  return fingerprintTree(root, [
    ".dockerignore",
    "bun.lock",
    "package.json",
    "src/apps/keycloak-theme",
    descriptorPath,
    "src/packages/design-tokens",
    "src/packages/styles",
    "src/packages/ui",
    "tsconfig.base.json",
  ]);
}

export function imageBuildCommand(runtime = "docker", identity = descriptor, fingerprint) {
  if (runtime !== "docker" && runtime !== "podman") {
    throw new Error("ASPIRE_CONTAINER_RUNTIME must be docker or podman.");
  }
  return {
    command: runtime,
    args: [
      "build",
      "-f",
      identity.dockerfile,
      "-t",
      identity.image,
      ...(fingerprint ? ["--label", `${labelName}=${fingerprint}`] : []),
      ".",
    ],
  };
}

function installedFingerprint(runtime, image) {
  const result = spawnSync(runtime, ["image", "inspect", image], {
    cwd: repositoryRoot,
    encoding: "utf8",
    shell: false,
  });
  if (result.status !== 0) return undefined;
  const images = JSON.parse(result.stdout);
  const installed = Array.isArray(images) ? images[0] : images;
  return installed?.Config?.Labels?.[labelName] ?? installed?.Labels?.[labelName];
}

export function ensureFixtureImage({
  root = repositoryRoot,
  runtime = "docker",
  endpoint,
  run = spawnSync,
} = {}) {
  root = realpathSync(root);
  const fingerprint = imageSourceFingerprint(root);
  const identity = JSON.parse(readFileSync(join(root, descriptorPath), "utf8"));
  const bases = [
    ...readFileSync(join(root, identity.dockerfile), "utf8").matchAll(
      /^FROM\s+(dhi\.io\/keycloak:\S+)/gm,
    ),
  ].map((match) => match[1]);
  const base = /^dhi\.io\/keycloak:(26\.8\.4-debian13)@sha256:[a-f0-9]{64}$/.exec(
    identity.baseImage,
  );
  if (!base || bases.length !== 2 || bases.some((entry) => entry !== identity.baseImage)) {
    throw new Error(
      "The Keycloak Dockerfile must use the descriptor's pinned base in both stages.",
    );
  }
  const owner = createHash("sha256").update(root).digest("hex").slice(0, 32);
  // Testcontainers selects the readiness port from the tag's leading Keycloak version.
  const image = `localhost/teck/keycloak-fixture:${base[1]}-${owner}-${fingerprint}`;
  const { command, args } = imageBuildCommand(runtime, { ...identity, image }, fingerprint);
  const prefix = endpoint ? [command === "podman" ? "--url" : "--host", endpoint] : [];
  const env = { ...process.env };
  if (endpoint) {
    delete env.DOCKER_CONTEXT;
    delete env.BUILDX_BUILDER;
  }
  const invoke = (args, stdio) => {
    const result = run(command, [...prefix, ...args], { cwd: root, env, encoding: "utf8", stdio });
    if (result.error) throw result.error;
    return result;
  };
  const inspect = () => {
    const result = invoke(["image", "inspect", image]);
    if (result.status !== 0) {
      if (result.status === 1 && /(?:no such image|image not known)/i.test(result.stderr ?? ""))
        return null;
      throw new Error(
        `Could not inspect fixture image ${image} (${result.status ?? result.signal}).`,
      );
    }
    const [installed] = JSON.parse(result.stdout);
    const id = installed?.Id;
    const label = (installed?.Config?.Labels ?? installed?.Labels)?.[labelName];
    return label === fingerprint && /^(?:sha256:)?[a-f0-9]{64}$/.test(id)
      ? { image, fingerprint, id: `sha256:${id.replace(/^sha256:/, "")}` }
      : null;
  };
  let verified = inspect();
  if (!verified) {
    const built = invoke(args, ["ignore", 2, 2]);
    if (built.status !== 0)
      throw new Error(`Fixture image build failed (${built.status ?? built.signal}).`);
    verified = inspect();
    if (!verified) throw new Error(`Built fixture image ${image} could not be verified.`);
  }
  if (imageSourceFingerprint(root) !== fingerprint) {
    throw new Error("Keycloak fixture image inputs changed during preparation.");
  }
  return verified;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    const options = process.argv.slice(2);
    const runtime = process.env.ASPIRE_CONTAINER_RUNTIME;
    if (options[0] === "--ensure-fixture" && options.length <= 2) {
      console.log(JSON.stringify(ensureFixtureImage({ runtime, endpoint: options[1] })));
    } else if (options.some((option) => option !== "--if-changed")) {
      throw new Error("Only --if-changed and --ensure-fixture are supported.");
    } else {
      const fingerprint = imageSourceFingerprint();
      const { command, args } = imageBuildCommand(runtime, descriptor, fingerprint);
      if (
        options.includes("--if-changed") &&
        installedFingerprint(command, descriptor.image) === fingerprint
      ) {
        console.log(`Keycloak image ${descriptor.image} matches source; build skipped.`);
      } else {
        const result = spawnSync(command, args, {
          cwd: repositoryRoot,
          stdio: "inherit",
          shell: false,
        });
        if (result.error) throw result.error;
        process.exitCode = result.status ?? 1;
      }
    }
  } catch (error) {
    console.error(error instanceof Error ? error.message : String(error));
    process.exitCode = 1;
  }
}
