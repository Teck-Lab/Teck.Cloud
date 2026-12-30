import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { appendFileSync, readFileSync } from "node:fs";
import { posix, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { serviceImages } from "./build-service-image.mjs";
import { documentationOnly, toolingOnly } from "./documentation-only.mjs";

const sha = /^[a-f0-9]{40}$/;
const git = (...args) =>
  execFileSync("git", args, { encoding: "utf8", maxBuffer: 32 * 1024 * 1024 });
const files = (...args) =>
  git(...args)
    .split("\0")
    .filter(Boolean);

export function scope({ event, target, base, head }, changed) {
  assert(
    ["pull_request", "merge_group", "schedule", "push", "workflow_dispatch"].includes(event),
    "Invalid security event",
  );
  if (event === "pull_request") {
    assert(target && sha.test(base) && sha.test(head), "Incomplete pull request metadata");
  }
  const full = event !== "pull_request" || target === "main";
  const docsOnly =
    (event === "pull_request" || event === "merge_group") && documentationOnly(changed);
  if (docsOnly) return { full, manifests: false, config: false, docsOnly };
  const manifests =
    (event !== "pull_request" && event !== "merge_group") ||
    changed.length === 0 ||
    changed.some((name) =>
      /^(deployment\/|\.github\/workflows\/security\.yml$|tools\/security-scope\.mjs$|\.trivy|\.kubescape|src\/aspire\/Teck.Cloud.AppHost\/Identity\/)/.test(
        name,
      ),
    );
  const config =
    full ||
    manifests ||
    changed.some((name) => {
      const file = posix.basename(name).toLowerCase();
      return (
        file.startsWith("dockerfile") ||
        file.startsWith("containerfile") ||
        /\.(?:dockerfile|tf|tfvars|hcl|json|ya?ml|bicep|template|tpl|cue|rego|toml)$/.test(file)
      );
    });
  return {
    full,
    // Preserve full dependency and configuration checks. Only the image
    // matrix may use the affected graph for verified tooling changes.
    affectedImages: (event === "pull_request" || event === "merge_group") && toolingOnly(changed),
    manifests,
    config,
    docsOnly,
  };
}

function packages(ecosystem, lock) {
  const values = new Set();
  if (ecosystem === "npm") {
    for (const entry of Object.values(lock.packages)) {
      assert(Array.isArray(entry) && typeof entry[0] === "string", "Malformed Bun resolution");
      const spec = entry[0];
      if (spec.includes("@workspace:")) continue;
      assert(
        /^(?:@[\w.-]+\/)?[\w.-]+@\d[\w.+-]*$/.test(spec),
        `Unsupported Bun resolution: ${spec}`,
      );
      values.add(spec);
    }
  } else {
    assert.equal(ecosystem, "nuget");
    for (const framework of Object.values(lock.dependencies)) {
      for (const [name, dependency] of Object.entries(framework)) {
        if (dependency.type === "Project") continue;
        assert(
          /^[\w.-]+$/.test(name) && /^\d[\w.+-]*$/.test(dependency.resolved),
          "Invalid NuGet resolution",
        );
        values.add(`${name}@${dependency.resolved}`);
      }
    }
  }
  return values;
}

export function addedPackages(ecosystem, previous, current) {
  const old = previous === undefined ? new Set() : packages(ecosystem, previous);
  return [...packages(ecosystem, current)].filter((value) => !old.has(value));
}

// GitHub Dependency Review does not cover every Bun and NuGet lockfile.
// Ask the advisory API only about new resolutions, grouped by ecosystem.
export async function checkAdvisories(ecosystem, items, request = fetch) {
  const findings = new Set();
  const advisoryOrigin = "https://api.github.com";
  const headers = { Accept: "application/vnd.github+json" };
  if (process.env.GH_TOKEN) headers.Authorization = `Bearer ${process.env.GH_TOKEN}`;
  for (let i = 0; i < items.length; i += 25) {
    let url = new URL(`${advisoryOrigin}/advisories`);
    url.searchParams.set("ecosystem", ecosystem);
    url.searchParams.set("affects", items.slice(i, i + 25).join(","));
    url.searchParams.set("per_page", "100");
    while (url) {
      assert(
        url.origin === advisoryOrigin,
        `GitHub advisory pagination must remain on ${advisoryOrigin}`,
      );
      const response = await request(url, { headers, signal: AbortSignal.timeout(30000) });
      assert(response.ok, `GitHub advisory lookup failed: ${response.status}`);
      const results = await response.json();
      assert(Array.isArray(results), "Invalid advisory response");
      for (const advisory of results) {
        assert(advisory.ghsa_id, "Missing advisory ID");
        assert(
          advisory.withdrawn_at == null || typeof advisory.withdrawn_at === "string",
          "Invalid advisory withdrawal",
        );
        if (advisory.withdrawn_at) continue;
        findings.add(advisory.ghsa_id);
      }
      const link = response.headers.get("link");
      const match = link ? /<([^>]+)>\s*;\s*rel="next"/.exec(link) : null;
      url = match ? new URL(match[1], url) : null;
    }
  }
  assert(
    !findings.size,
    `${ecosystem} advisories for newly resolved packages: ${[...findings].join(", ")}`,
  );
}

async function auditDelta(base) {
  assert(sha.test(base), "Invalid PR base");
  const locks = ["bun.lock", ":(glob)**/packages*.lock.json"];
  const existing = new Set(files("ls-tree", "-r", "-z", "--name-only", base));
  const added = { npm: new Set(), nuget: new Set() };
  for (const name of files(
    "diff",
    "--no-renames",
    "--diff-filter=AMT",
    "--name-only",
    "-z",
    base,
    "HEAD",
    "--",
    ...locks,
  )) {
    const ecosystem = name === "bun.lock" ? "npm" : "nuget";
    const parse = (input) =>
      ecosystem === "npm" ? Bun.JSONC.parse(input) : JSON.parse(input.replace(/^\uFEFF/, ""));
    const previous = existing.has(name) ? parse(git("show", `${base}:${name}`)) : undefined;
    const current = parse(git("show", `HEAD:${name}`));
    for (const item of addedPackages(ecosystem, previous, current)) added[ecosystem].add(item);
  }
  for (const [ecosystem, values] of Object.entries(added)) {
    console.log(`New ${ecosystem} versions:`, [...values]);
    try {
      await checkAdvisories(ecosystem, [...values]);
    } catch (error) {
      console.error(error.message);
      process.exitCode = 1;
    }
  }
}

const builds = {
  ...Object.fromEntries(
    [...serviceImages()].map(([name, { image }]) => [
      name,
      ["tools/build-service-image.mjs", image],
    ]),
  ),
  "keycloak-theme": [
    "src/apps/keycloak-theme/image/build.mjs",
    "src/aspire/Teck.Cloud.AppHost/Identity/runtime.json",
  ],
  "Identity.TestHost": [
    "tests/fixtures/Identity.TestHost/build-image.mjs",
    "localhost/teck/identity-probe:local",
  ],
  "Identity.ClusterProbe": [
    "tests/fixtures/Identity.ClusterProbe/build-image.mjs",
    "localhost/teck/identity-cluster-probe:local",
  ],
};

export function selectImages(names, full = false) {
  assert(
    Array.isArray(names) && names.every((name) => Object.hasOwn(builds, name)),
    "Missing image scan mapping",
  );
  if (full)
    assert.deepEqual([...names].sort(), Object.keys(builds).sort(), "Incomplete image inventory");
  return names;
}

export function imageMatrix(names, full) {
  return selectImages(names, full).map((name) => {
    const [script, source] = builds[name];
    const image =
      name === "keycloak-theme" ? JSON.parse(readFileSync(source, "utf8")).image : source;
    assert(/^localhost\/teck\/[\w.-]+:[\w.-]+$/.test(image), "Unexpected local image name");
    return { name, script, image };
  });
}

function images(full, base) {
  const args = ["run", "nx", "show", "projects", "--with-target=container:build", "--json"];
  if (!full) {
    assert(sha.test(base), "Missing image comparison base");
    args.push("--affected", `--base=${base}`, "--head=HEAD");
  }
  return imageMatrix(JSON.parse(execFileSync("bun", args, { encoding: "utf8" })), full);
}

function pullRequestBase(base, head) {
  assert(sha.test(base) && sha.test(head), "Missing PR revisions");
  const [merge, parent, source, ...extra] = git("rev-list", "--parents", "-1", "HEAD")
    .trim()
    .split(" ");
  assert.equal(merge, process.env.GITHUB_SHA, "Unexpected checkout merge");
  assert(source && !extra.length, "Expected a two-parent PR merge");
  assert.equal(source, head, "Unexpected checkout head");
  // GitHub can refresh the test merge while an edited PR still reports an older base.
  // Only accept forward movement and compare with the actual target parent.
  if (parent !== base) {
    assert.equal(git("merge-base", base, parent).trim(), base, "Unexpected checkout base");
  }
  return parent;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const {
    GITHUB_EVENT_NAME: event,
    GITHUB_BASE_REF: target,
    BASE_SHA: base,
    HEAD_SHA: head,
    GITHUB_OUTPUT: output,
  } = process.env;
  switch (process.argv[2]) {
    case "plan": {
      const pr = event === "pull_request";
      const queued = event === "merge_group";
      if (queued) {
        assert(sha.test(base) && sha.test(head), "Missing merge group revisions");
        assert.equal(git("rev-parse", "HEAD").trim(), head, "Unexpected merge group head");
      }
      const comparison = pr ? pullRequestBase(base, head) : base;
      const result = scope(
        { event, target, base: comparison, head },
        pr || queued ? files("diff", "--name-only", "--no-renames", "-z", comparison, "HEAD") : [],
      );
      if (pr || queued) appendFileSync(output, `base=${comparison}\n`);
      for (const [key, value] of Object.entries(result))
        appendFileSync(output, `${key}=${value}\n`);
      console.log(result);
      break;
    }
    case "audit":
      await auditDelta(base);
      break;
    case "images":
      assert(["true", "false"].includes(process.env.FULL_SCAN));
      process.stdout.write(JSON.stringify(images(process.env.FULL_SCAN === "true", base)));
      break;
    default:
      throw new Error("Unknown security operation");
  }
}
