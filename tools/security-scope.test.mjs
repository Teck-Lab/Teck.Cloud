import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";
import { serviceImages } from "./build-service-image.mjs";
import {
  addedPackages,
  checkAdvisories,
  imageMatrix,
  scope,
  selectImages,
} from "./security-scope.mjs";

const base = "a".repeat(40);
const head = "b".repeat(40);
const child = { event: "pull_request", target: "integration/work", base, head };
const readWorkflow = (name) =>
  parse(readFileSync(new URL(`../.github/workflows/${name}.yml`, import.meta.url), "utf8"));

test("PR scope follows the target and fails closed on missing revisions", () => {
  for (const target of ["integration/work", "feature", "main-copy"]) {
    const result = scope({ ...child, target }, ["README.md"]);
    assert.equal(result.full, false);
    assert.equal(result.manifests, false);
    assert.equal(result.config, false);
  }
  for (const event of ["push", "workflow_dispatch", "schedule", "pull_request", "merge_group"]) {
    const result = scope({ event, target: "main", base, head }, []);
    assert(result.full && result.manifests && result.config);
  }
  assert.throws(() => scope({ ...child, base: "" }, []));
  assert.throws(() => scope({ ...child, head: "--all" }, []));
  assert.throws(() => scope({ ...child, target: "" }, []));
  assert.throws(() => scope({ event: "unexpected" }, []));
});

test("only verified prose and documentation assets avoid full image and configuration scans", () => {
  for (const event of ["pull_request", "merge_group"]) {
    const meta = { event, target: "main", base, head };
    const docs = [
      "docs/guide.md",
      "README.md",
      "src/apps/ui/AGENTS.md",
      "openspec/changes/task/design.md",
      "contracts/api.md",
      "docs/diagram.mmd",
      "docs/screenshots/a.png",
    ];
    const plan = scope(meta, docs);
    assert.equal(plan.docsOnly, true);
    assert.equal(plan.config || plan.manifests, false);
    for (const other of [
      "docs/example.js",
      "docs/guide.mdx",
      "docs/config.yaml",
      "openspec/config.yaml",
      "src/service.cs",
      "src/app/image.png",
      "bun.lock",
      ".github/workflows/ci.yml",
    ]) {
      const mixed = scope(meta, [...docs, other]);
      assert.equal(mixed.docsOnly, false, other);
      assert.ok(mixed.full && mixed.config);
      assert.equal(mixed.manifests, false, other);
    }
    assert.equal(scope(meta, []).docsOnly, false);
  }
  for (const event of ["push", "schedule", "workflow_dispatch"]) {
    assert.equal(scope({ event }, ["docs/guide.md"]).docsOnly, false);
  }
});

test("the planner checks merge parents and queue heads and ignores inherited resolutions", (t) => {
  const cwd = mkdtempSync(join(tmpdir(), "teck-pr-scope-"));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const env = {
    ...process.env,
    GITHUB_EVENT_NAME: "pull_request",
    GITHUB_BASE_REF: child.target,
    GITHUB_OUTPUT: join(cwd, "outputs"),
  };
  const run = (cmd, ...args) =>
    execFileSync(cmd, args, { cwd, env, encoding: "utf8", stdio: "pipe" }).trim();
  const git = (...args) =>
    run("git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", ...args);
  git("init", "--quiet");
  const commit = (text, ...parents) => {
    writeFileSync(join(cwd, "bun.lock"), text);
    git("add", "bun.lock");
    return git(
      "commit-tree",
      git("write-tree"),
      "-m",
      "fixture",
      ...parents.flatMap((id) => ["-p", id]),
    );
  };
  const lock = '{"packages":{"old":["old@1.2.3"],},}';
  env.BASE_SHA = commit(lock);
  env.HEAD_SHA = commit(`// changed formatting\n${lock}`, env.BASE_SHA);
  env.GITHUB_SHA = commit(`${lock}\n`, env.BASE_SHA, env.HEAD_SHA);
  git("update-ref", "HEAD", env.GITHUB_SHA);
  const helper = fileURLToPath(new URL("./security-scope.mjs", import.meta.url));
  run(process.execPath, helper, "plan");
  const outputs = readFileSync(env.GITHUB_OUTPUT, "utf8").split("\n");
  assert(outputs.includes("full=false"));
  assert(!outputs.some((line) => line.startsWith("history=")));
  assert.match(run("bun", helper, "audit"), /New npm versions: \[\]/);

  // An edited PR can retain the original base SHA after GitHub refreshes its test merge.
  git("read-tree", env.BASE_SHA);
  writeFileSync(join(cwd, "README.md"), "PR docs");
  git("add", "README.md");
  env.HEAD_SHA = git("commit-tree", git("write-tree"), "-m", "docs", "-p", env.BASE_SHA);
  git("read-tree", env.BASE_SHA);
  const advanced = commit(`// main changed the lockfile\n${lock}`, env.BASE_SHA);
  git("add", "README.md");
  env.GITHUB_SHA = git(
    "commit-tree",
    git("write-tree"),
    "-m",
    "merge",
    "-p",
    advanced,
    "-p",
    env.HEAD_SHA,
  );
  git("update-ref", "HEAD", env.GITHUB_SHA);
  writeFileSync(env.GITHUB_OUTPUT, "");
  assert.match(run(process.execPath, helper, "plan"), /docsOnly: true/);
  assert(readFileSync(env.GITHUB_OUTPUT, "utf8").split("\n").includes(`base=${advanced}`));

  const merge = env.GITHUB_SHA;
  env.GITHUB_SHA = env.HEAD_SHA;
  assert.throws(() => run(process.execPath, helper, "plan"), /Unexpected checkout merge/);
  env.GITHUB_SHA = merge;
  env.BASE_SHA = env.HEAD_SHA;
  assert.throws(() => run(process.execPath, helper, "plan"), /Unexpected checkout base/);
  env.BASE_SHA = advanced;
  env.HEAD_SHA = env.BASE_SHA;
  assert.throws(() => run(process.execPath, helper, "plan"), /Unexpected checkout head/);

  env.GITHUB_EVENT_NAME = "merge_group";
  assert.throws(() => run(process.execPath, helper, "plan"), /Unexpected merge group head/);
  env.BASE_SHA = git("rev-parse", "HEAD");
  writeFileSync(join(cwd, "README.md"), "docs");
  git("add", "README.md");
  env.HEAD_SHA = git("commit-tree", git("write-tree"), "-m", "docs", "-p", env.BASE_SHA);
  git("update-ref", "HEAD", env.HEAD_SHA);
  assert.match(run(process.execPath, helper, "plan"), /docsOnly: true/);
  git("mv", "bun.lock", "former-lock.md");
  env.HEAD_SHA = git("commit-tree", git("write-tree"), "-m", "rename", "-p", env.HEAD_SHA);
  git("update-ref", "HEAD", env.HEAD_SHA);
  assert.match(run(process.execPath, helper, "plan"), /docsOnly: false/);
});

test("the optional KETE image uses the pinned identity base and a checksummed provider", () => {
  const { baseImage } = JSON.parse(
    readFileSync("src/aspire/Teck.Cloud.AppHost/Identity/runtime.json", "utf8"),
  );
  assert.match(baseImage, /^dhi\.io\/keycloak:[^@]+@sha256:[a-f0-9]{64}$/);
  const recipe = readFileSync("tests/fixtures/keycloak-kete/Dockerfile", "utf8");
  assert.deepEqual(recipe.match(/^FROM .+$/gm), [`FROM ${baseImage}`]);
  assert.match(recipe, /^ADD .*--checksum=sha256:[a-f0-9]{64} .*\/kete\.jar /m);
});

test("manifest inputs and deletions select all checks for the deployment", () => {
  for (const file of [
    "deployment/local/identity/kustomization.yaml",
    "deployment/policies/removed",
    ".github/workflows/security.yml",
    "tools/security-scope.mjs",
  ]) {
    for (const meta of [
      child,
      { ...child, target: "main" },
      { event: "merge_group", base, head },
    ]) {
      const result = scope(meta, ["openspec/config.yaml", file]);
      assert(result.manifests && result.config, file);
    }
  }
  assert.deepEqual(selectImages(["Identity.TestHost"]), ["Identity.TestHost"]);
  assert.throws(() => selectImages(["unknown"]));
  assert.throws(() => selectImages([], true));
});

test("parallel restores never share writable NuGet package state, including new services", () => {
  const dockerfiles = [...serviceImages().values()].map(({ dockerfile }) => dockerfile);
  dockerfiles.push(
    "templates/service/content/src/services/domainSlug/serviceSlug/SampleService.Host/Dockerfile",
  );
  for (const file of dockerfiles) {
    const text = readFileSync(file, "utf8");
    assert.doesNotMatch(text, /--mount=type=cache,.*(?:nuget|NuGet)/, file);
    assert.match(
      text,
      /RUN dotnet restore .* --locked-mode[\s\S]*RUN dotnet publish .* --no-restore/,
      file,
    );
  }
});

test("image matrix validates every selected build and its local scan target", () => {
  const projects = [
    ...serviceImages().keys(),
    "keycloak-theme",
    "Identity.ClusterProbe",
    "Identity.TestHost",
  ];
  const matrix = imageMatrix(projects, true);
  assert.deepEqual(
    matrix.map((row) => row.name),
    projects,
  );
  assert.equal(new Set(matrix.map((row) => row.image)).size, projects.length);
  assert.equal(
    matrix.find((row) => row.name === "Orders.Host").image,
    "localhost/teck/orders:local",
  );
  assert.throws(() => imageMatrix(["Orders.Host"], true));
  assert.throws(() => imageMatrix(["--other"], false));
  assert.deepEqual(imageMatrix([], false), []);
});

test("service image scans cover the four hosts and default to pinned non-dev runtimes", () => {
  const images = serviceImages();
  const hosts = ["Orders.Host", "Licensing.Host", "AdminGateway.Host", "CustomerGateway.Host"];
  assert.deepEqual(selectImages(hosts), hosts);
  for (const [name, { dockerfile }] of images) {
    const text = readFileSync(dockerfile, "utf8");
    const stages = text.match(/^FROM .+$/gm);
    assert.match(
      stages.at(-2),
      /^FROM dhi\.io\/aspnetcore:[\w.-]+-dev@sha256:[a-f0-9]{64} AS dev$/,
    );
    assert.match(
      stages.at(-1),
      /^FROM dhi\.io\/aspnetcore:\d+\.\d+\.\d+@sha256:[a-f0-9]{64} AS prod$/,
    );
    const [build, dev, prod] = text.split(/^FROM /m).slice(1);
    assert.match(build, /dotnet restore .* --locked-mode/);
    assert.match(build, /dotnet publish .* --no-restore/);
    for (const runtime of [dev, prod]) {
      assert.match(runtime, /^USER 65532:65532\r?$/m);
      assert.ok(runtime.includes(`${name}.dll"`), name);
    }
  }
});

test("configuration checks match container filenames and final extensions only", () => {
  for (const file of [
    "Dockerfile",
    "src/app/Dockerfile.prod",
    "src/app/Containerfile",
    "build/service.Dockerfile",
    "charts/Chart.yaml",
    "infra/main.tf",
    "infra/settings.JSON",
  ]) {
    assert.equal(scope(child, [file]).config, true, file);
  }
  for (const file of [
    "src/app/App.cs",
    "docs/Dockerfile/README.md",
    "infra/main.tf.backup",
    "examples/Chart.yaml.txt",
    "docs/OtherContainerfile",
  ]) {
    assert.equal(scope(child, [file]).config, false, file);
  }
});

test("delta includes transitive and scoped packages, excludes inherited versions and project references", () => {
  const old = { packages: { a: ["a@1.2.3"], b: ["@org/b@1.0.0"] } };
  const current = {
    packages: { ...old.packages, b: ["@org/b@1.0.1"], c: ["app@workspace:src/app"] },
  };
  assert.deepEqual(addedPackages("npm", old, current), ["@org/b@1.0.1"]);
  const nuget = (resolved) => ({
    dependencies: {
      net10: {
        Test: { type: "Transitive", resolved },
        Library: { type: "Project" },
        Other: { type: "CentralTransitive", resolved: "1.0.0" },
      },
    },
  });
  assert.deepEqual(addedPackages("nuget", nuget("1.0.0"), nuget("1.1.0")), ["Test@1.1.0"]);
  assert.deepEqual(addedPackages("nuget", undefined, nuget("1.1.0")).sort(), [
    "Other@1.0.0",
    "Test@1.1.0",
  ]);
  assert.throws(() => addedPackages("nuget", undefined, {}));
  assert.throws(() => addedPackages("npm", undefined, { packages: { bad: ["???"] } }));
});

test("advisory lookup rejects findings, malformed reports and unavailable feeds", async () => {
  const items = ["@org/a@1.2.3", "b@2.0.0"];
  await checkAdvisories("npm", items, async (url) => {
    assert.equal(url.searchParams.get("affects"), items.join(","));
    return Response.json([]);
  });
  await checkAdvisories("npm", items, async () =>
    Response.json([{ ghsa_id: "GHSA-withdrawn", withdrawn_at: "2026-10-22T19:21:04Z" }]),
  );
  await assert.rejects(
    checkAdvisories("npm", items, async () =>
      Response.json([
        { ghsa_id: "GHSA-withdrawn", withdrawn_at: "2026-10-22T19:21:04Z" },
        { ghsa_id: "GHSA-active", withdrawn_at: null },
      ]),
    ),
    /GHSA-active/,
  );
  for (const response of [
    Response.json([{ ghsa_id: "GHSA-test" }]),
    Response.json({}),
    new Response("", { status: 403 }),
  ]) {
    await assert.rejects(checkAdvisories("npm", items, async () => response));
  }
});

test("advisory lookup follows same-origin pagination and fails closed", async () => {
  const items = ["@org/a@1.2.3"];
  const withdrawn = { ghsa_id: "GHSA-withdrawn", withdrawn_at: "2026-10-22T19:21:04Z" };
  const next = "https://api.github.com/advisories?after=page-2";
  const firstPage = () =>
    Response.json([withdrawn], { headers: { link: `<${next}>; rel="next"` } });

  await assert.rejects(
    checkAdvisories("npm", items, async (url) => {
      if (url.href === next) {
        return Response.json([{ ghsa_id: "GHSA-active-page-two", withdrawn_at: null }]);
      }
      assert.equal(url.searchParams.get("affects"), items.join(","));
      return firstPage();
    }),
    /GHSA-active-page-two/,
  );

  await assert.rejects(
    checkAdvisories("npm", items, async (url) => {
      if (url.href === next) return new Response("", { status: 503 });
      assert.equal(url.searchParams.get("affects"), items.join(","));
      return firstPage();
    }),
    /GitHub advisory lookup failed: 503/,
  );

  let pages = 0;
  await checkAdvisories("npm", items, async (url) => {
    pages += 1;
    if (url.href === next) return Response.json([withdrawn]);
    assert.equal(url.searchParams.get("affects"), items.join(","));
    return firstPage();
  });
  assert.equal(pages, 2);

  for (const continuation of [
    "https://evil.example/advisories?after=page-2",
    "http://api.github.com/advisories?after=page-2",
  ]) {
    const seen = [];
    await assert.rejects(
      checkAdvisories("npm", items, async (url) => {
        seen.push(url.origin);
        if (seen.length > 1) return Response.json([]);
        return Response.json([withdrawn], {
          headers: { link: `<${continuation}>; rel="next"` },
        });
      }),
      /GitHub advisory pagination must remain on https:\/\/api\.github\.com/,
    );
    assert.deepEqual(seen, ["https://api.github.com"]);
  }
});

test("weekly runs stay independent from pushes and each scanner is required", () => {
  const security = readWorkflow("security");
  assert.deepEqual(security.on.schedule, [{ cron: "23 5 * * 1" }]);
  assert.match(security.concurrency.group, /github.event_name/);
  assert.match(
    security.concurrency.group,
    /github\.event\.pull_request\.number \|\| github\.run_id/,
  );
  assert.deepEqual(security.on.push.branches, ["main"]);
  assert.deepEqual(security.on.merge_group, { types: ["checks_requested"] });
  assert.equal(
    security.jobs.scorecard.if,
    "github.event_name == 'push' || github.event_name == 'schedule'",
  );
  assert.equal(security.jobs.scorecard["continue-on-error"], true);
  assert(!security.jobs.gate.needs.includes("scorecard"));
  assert.equal(security.jobs.codeql.if, undefined);
  assert.equal(security.jobs["dependency-review"].if, "github.event_name == 'pull_request'");
  assert.equal(security.jobs.dependencies.needs, "scope");
  const secrets = security.jobs["secrets-scan"];
  assert.equal(secrets.needs, undefined);
  assert.equal(secrets.steps[0].with["fetch-depth"], 0);
  const scan = secrets.steps.find((step) => step.run?.includes("tools/gitleaks-range.mjs"));
  assert.match(scan.run, /range=\$\(node tools\/gitleaks-range\.mjs\)/);
  assert.match(scan.run, /git rev-list -1 "\$range"/);
  assert.match(scan.run, /--log-opts="\$range" --redact/);
  for (const id of [
    "scope",
    "dependencies",
    "secrets-scan",
    "images",
    "configuration",
    "kubernetes-manifests",
  ]) {
    assert(security.jobs.gate.needs.includes(id));
    assert(!security.jobs[id]["continue-on-error"]);
  }
  const deltaAudit = readWorkflow("ci").env.TECK_DELTA_AUDIT;
  assert.match(deltaAudit, /github.base_ref != 'main'/);
  for (const id of ["scope", "dependencies", "images", "codeql"]) {
    assert.equal(security.jobs[id].env?.TECK_DELTA_AUDIT, deltaAudit, id);
  }
});

test("OpenSSF publication rejects workflow and Scorecard job env or defaults", () => {
  const security = readWorkflow("security");
  const scorecard = security.jobs.scorecard;
  for (const section of [security, scorecard]) {
    assert.equal(section.env, undefined);
    assert.equal(section.defaults, undefined);
  }
  const action = scorecard.steps.find((step) => step.uses?.startsWith("ossf/scorecard-action@"));
  assert.equal(action.with.publish_results, true);
});

test("tooling-only PRs and queued groups use affected images without reducing other main checks", () => {
  const files = ["tools/aspire-preview.mjs", "tools/aspire-preview.test.mjs", "docs/guide.md"];
  for (const event of ["pull_request", "merge_group"]) {
    const meta = { event, target: "main", base, head };
    const plan = scope(meta, files);
    assert.ok(plan.full && plan.config && plan.affectedImages && !plan.docsOnly);
    for (const path of [
      "tools/build-service-image.mjs",
      "src/services/orders/Program.cs",
      "bun.lock",
      "Dockerfile",
    ]) {
      assert.equal(scope(meta, [...files, path]).affectedImages, false);
    }
  }
  for (const event of ["push", "schedule", "workflow_dispatch"])
    assert.equal(scope({ event }, files).affectedImages, false);
  const security = readWorkflow("security");
  const { steps } = security.jobs.scope;
  const env = steps.find((s) => s.id === "selection").env;
  assert.equal(
    env.FULL_SCAN,
    `\${{ steps.plan.outputs.full == 'true' && steps.plan.outputs.affectedImages != 'true' }}`,
  );
  assert.match(steps.find((s) => s.id === "plan").env.BASE_SHA, /merge_group.base_sha/);
  assert.equal(env.BASE_SHA, `\${{ steps.plan.outputs.base }}`);
  assert.equal(security.jobs.scope.outputs.base, env.BASE_SHA);
  const audit = security.jobs.dependencies.steps.find((s) =>
    s.run?.includes("security-scope.mjs audit"),
  );
  assert.equal(audit.env.BASE_SHA, `\${{ needs.scope.outputs.base }}`);
});
