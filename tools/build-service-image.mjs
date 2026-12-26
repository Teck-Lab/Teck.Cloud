import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, globSync } from "node:fs";
import path from "node:path";

const root = path.resolve(import.meta.dirname, "..");

// Only executable service projects own images. Their parent directory supplies the image name.
export function serviceImages(cwd = root) {
  const images = new Map();
  const tags = new Set();
  for (const project of globSync("src/services/*/*/*.Host/*.Host.csproj", { cwd })) {
    const name = path.basename(project, ".csproj");
    const dir = path.dirname(path.dirname(project));
    const slug = path.basename(dir);
    const dockerfile = path.join(path.dirname(project), "Dockerfile");
    if (!existsSync(path.join(cwd, dockerfile))) continue;
    assert.match(name, /^[A-Za-z][A-Za-z0-9]*\.Host$/);
    assert.match(slug, /^[a-z][a-z0-9-]*$/);
    const image = `localhost/teck/${slug}:local`;
    assert(!images.has(name) && !tags.has(image), `Duplicate service image: ${name}`);
    images.set(name, { dockerfile, image });
    tags.add(image);
  }
  return images;
}

if (import.meta.main) {
  const name = process.argv[2] ?? process.env.TECK_IMAGE_PROJECT;
  const target = serviceImages().get(name);
  assert(target, `Unknown service image: ${name}`);
  const runtime = process.env.ASPIRE_CONTAINER_RUNTIME ?? "docker";
  assert(["docker", "podman"].includes(runtime), "Expected docker or podman");
  execFileSync(
    runtime,
    [
      "build",
      ...(runtime === "podman" ? ["--ignorefile", `${target.dockerfile}.dockerignore`] : []),
      "--target",
      "prod",
      "--build-arg",
      `TECK_DELTA_AUDIT=${process.env.TECK_DELTA_AUDIT === "true"}`,
      "-f",
      target.dockerfile,
      "-t",
      target.image,
      ".",
    ],
    { cwd: root, stdio: "inherit" },
  );
}
