import assert from "node:assert/strict";
import fs, {
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from "node:fs";
import { syncBuiltinESMExports } from "node:module";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import test from "node:test";
import { createElement } from "react";
import {
  ensureFixtureImage,
  fingerprintTree,
  imageBuildCommand,
  imageSourceFingerprint,
  previewImage,
} from "./image/build.mjs";
import {
  accountControlLabels,
  accountLanguageLinks,
  accountProfileFields,
} from "./src/account-presentation.ts";
import { useThemeConfig } from "./src/branding.ts";
import { messageText } from "./src/message-text.ts";
import { i18nToString as accountMessage } from "./src/vendor/keycloak-theme/account/utils/i18n.ts";
import { parseRealmLogoConfig } from "./src/vendor/keycloak-theme/lib/realmLogoConfig.ts";
import { hexToHslTuple } from "./src/vendor/keycloak-theme/lib/themeColors.ts";
import { i18nToString as loginMessage } from "./src/vendor/keycloak-theme/login/utils/i18n.ts";

for (const [area, message] of Object.entries({ login: loginMessage, account: accountMessage })) {
  test(`${area} messages extract nested React children and numeric labels`, () => {
    const nested = createElement("span", null, "Welcome ", createElement("strong", null, "Ada"));
    assert.equal(message({ msg: () => nested }, "welcome"), "Welcome Ada");
    assert.equal(message({ msg: () => createElement("span", null, 0) }, "count"), "0");
  });
}

test("account messages extract only display text from translated HTML", () => {
  const html = "  Sign <strong>in &amp; continue</strong><!-- tip --><br>2 &lt; 3  ";
  const message = { props: { dangerouslySetInnerHTML: { __html: html } } };
  assert.equal(
    accountMessage({ msg: () => message }, "accountTitleHtml"),
    "Sign in & continue2 < 3",
  );
});

test("titles keep readable text, handle broken markup and allow a fallback", () => {
  assert.equal(messageText("  Welcome <b>Ada &amp; <i>Jo</i>"), "Welcome Ada & Jo");
  assert.equal(messageText("1 < 2 &lt;literal&gt;"), "1 < 2 <literal>");
  assert.equal(messageText("<style>p{}</style><script>hidden</script><img>"), "");
  assert.equal(messageText(" <span> </span> "), "");
  const i18n = { msg: () => "<b>{0}</b> &amp; Co" };
  assert.equal(accountMessage(i18n, "accountTitleHtml", undefined, "Ada"), "Ada & Co");
});

test("static branding does not consult network or browser storage", () => {
  assert.deepEqual(useThemeConfig("tenant-a"), {});
  assert.deepEqual(useThemeConfig("tenant-b"), {});
});
test("theme colors reject malformed input and convert black/white/red", () => {
  assert.equal(hexToHslTuple("invalid"), null);
  assert.equal(hexToHslTuple("#000000"), "0 0% 0%");
  assert.equal(hexToHslTuple("#ffffff"), "0 0% 100%");
  assert.equal(hexToHslTuple("#ff0000"), "0 100% 50%");
});
test("realm logo parsing is safe with absent or empty values", () => {
  assert.deepEqual(parseRealmLogoConfig(undefined), {});
  assert.deepEqual(parseRealmLogoConfig("<!--logo-light:   -->"), {});
});
test("production bundle omits the uninstalled theme-config SPI request", () => {
  const assets = new URL("./dist/assets/", import.meta.url);
  const scripts = readdirSync(assets).filter((name) => name.endsWith(".js"));
  assert.ok(scripts.length > 0);
  for (const name of scripts)
    assert.doesNotMatch(readFileSync(new URL(name, assets), "utf8"), /theme-config/);
});

test("preview image tags require a dynamic image ID and reject numbered slots", () => {
  const base = "localhost/teck/keycloak:26.8.4-dhi-theme-local";
  assert.equal(previewImage(base, {}), base);
  assert.equal(
    previewImage(base, { TECK_PREVIEW_RUN: "/tmp/run", TECK_PREVIEW_IMAGE: "0123456789abcdef" }),
    `${base}-preview-0123456789abcdef`,
  );
  for (const numbered of ["1", "2", "3"]) {
    assert.throws(
      () => previewImage(base, { TECK_PREVIEW_RUN: "/tmp/run", TECK_PREVIEW_IMAGE: numbered }),
      /Invalid preview image ID/,
    );
  }
  for (const environment of [
    { TECK_PREVIEW_RUN: "/tmp/run", TECK_PREVIEW_SLOT: "1" },
    { TECK_PREVIEW_RUN: "/tmp/run", TECK_PREVIEW_IMAGE: "0123456789ABCDEF" },
    { TECK_PREVIEW_RUN: "/tmp/run", TECK_PREVIEW_IMAGE: "0123456789abcde" },
  ]) {
    assert.throws(() => previewImage(base, environment), /Invalid preview image ID/);
  }
});

test("image builder follows Aspire's Docker or Podman runtime", () => {
  assert.equal(imageBuildCommand().command, "docker");
  const docker = imageBuildCommand("docker");
  const podman = imageBuildCommand("podman");
  assert.equal(podman.command, "podman");
  assert.deepEqual(podman.args, docker.args);
  assert.equal(podman.args[podman.args.indexOf("-t") + 1], runtime.image);
});
test("image cache fingerprint changes with source but ignores generated outputs", () => {
  const root = mkdtempSync(join(tmpdir(), "teck-theme-fingerprint-"));
  try {
    mkdirSync(join(root, "source"));
    writeFileSync(join(root, "source", "page.tsx"), "original");
    const initial = fingerprintTree(root, ["source"]);
    mkdirSync(join(root, "source", "dist_keycloak"));
    writeFileSync(join(root, "source", "dist_keycloak", "theme.jar"), "generated");
    const generated = join(root, "source", "public", "keycloakify-dev-resources");
    mkdirSync(generated, { recursive: true });
    writeFileSync(join(generated, "account.css"), "generated");
    assert.equal(fingerprintTree(root, ["source"]), initial);
    writeFileSync(join(root, "source", "page.tsx"), "changed");
    assert.notEqual(fingerprintTree(root, ["source"]), initial);
    const build = imageBuildCommand("podman", runtime, initial);
    assert.deepEqual(build.args.slice(-3, -1), [
      "--label",
      `org.teck.cloud.source-sha256=${initial}`,
    ]);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test("fingerprinting rejects a file replaced between open and read", (t) => {
  const root = mkdtempSync(join(tmpdir(), "teck-theme-replaced-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const file = join(root, "source");
  const replacement = join(root, "replacement");
  writeFileSync(file, "first");
  writeFileSync(replacement, "second");
  const open = fs.openSync;
  const hook = t.mock.method(fs, "openSync", (path, flags) => {
    const fd = open(path, flags);
    if (path === file) {
      // Windows allows moving an open file but refuses to overwrite it in place.
      if (process.platform === "win32") fs.renameSync(file, join(root, "original"));
      fs.renameSync(replacement, file);
    }
    return fd;
  });
  syncBuiltinESMExports();
  try {
    assert.throws(() => fingerprintTree(root, ["source"]), /Fingerprint input changed/);
  } finally {
    hook.mock.restore();
    syncBuiltinESMExports();
  }
});

test("fingerprinting a symlink hashes the link without opening its target", {
  skip: process.platform === "win32",
}, (t) => {
  const root = mkdtempSync(join(tmpdir(), "teck-theme-link-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const link = join(root, "link");
  symlinkSync("absent", link);
  const initial = fingerprintTree(root, ["link"]);
  writeFileSync(join(root, "absent"), "new target content");
  assert.equal(fingerprintTree(root, ["link"]), initial);
  rmSync(link);
  symlinkSync("different", link);
  assert.notEqual(fingerprintTree(root, ["link"]), initial);
});

test("Keycloak image fingerprint changes for a preset-only edit", () => {
  const root = mkdtempSync(join(tmpdir(), "teck-theme-preset-fingerprint-"));
  try {
    for (const path of [
      ".dockerignore",
      "bun.lock",
      "package.json",
      "tsconfig.base.json",
      "src/apps/keycloak-theme/src/main.tsx",
      "src/aspire/Teck.Cloud.AppHost/Identity/runtime.json",
      "src/packages/design-tokens/tokens.json",
      "src/packages/styles/tailwind.js",
      "src/packages/ui/button.tsx",
    ]) {
      const file = join(root, path);
      mkdirSync(dirname(file), { recursive: true });
      writeFileSync(file, "placeholder");
    }
    const preset = join(root, "src/packages/styles/tailwind.js");
    writeFileSync(preset, 'export default { darkMode: "class" };\n');
    const initial = imageSourceFingerprint(root);
    writeFileSync(preset, 'export default { darkMode: "media" };\n');
    assert.notEqual(imageSourceFingerprint(root), initial);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test("image builder rejects an arbitrary executable or shell command", () => {
  for (const runtime of ["", "sh", "docker; echo injected", "../podman"]) {
    assert.throws(() => imageBuildCommand(runtime), /must be docker or podman/);
  }
});

const runtime = JSON.parse(
  readFileSync(
    new URL("../../aspire/Teck.Cloud.AppHost/Identity/runtime.json", import.meta.url),
    "utf8",
  ),
);

test("image build consumes the shared descriptor candidate instead of a duplicated tag", () => {
  const candidate = { ...runtime, image: "teck/keycloak:test-candidate" };
  const build = imageBuildCommand("podman", candidate);
  assert.equal(build.args[build.args.indexOf("-t") + 1], candidate.image);
  assert.equal(build.args[build.args.indexOf("-f") + 1], candidate.dockerfile);
});

test("optimized and final Keycloak stages use the descriptor's exact digest-pinned base", () => {
  const dockerfile = readFileSync(
    new URL(`../../../${runtime.dockerfile}`, import.meta.url),
    "utf8",
  );
  const bases = [...dockerfile.matchAll(/^FROM (dhi\.io\/keycloak:\S+)/gm)].map(
    (match) => match[1],
  );
  assert.match(runtime.baseImage, /^dhi\.io\/keycloak:26\.8\.4-debian13@sha256:[a-f0-9]{64}$/);
  assert.doesNotMatch(dockerfile, /guava-.*\.jar/);
  assert.match(dockerfile, /^USER 65532:65532$/m);
  assert.equal(bases.length, 2);
  assert.deepEqual(bases, [runtime.baseImage, runtime.baseImage]);
});

function fixtureCheckout(t) {
  const root = mkdtempSync(join(tmpdir(), "teck-keycloak-fixture-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  for (const [file, contents] of Object.entries({
    ".dockerignore": "",
    "bun.lock": "",
    "package.json": "{}",
    "tsconfig.base.json": "{}",
    [runtime.dockerfile]: `FROM ${runtime.baseImage} AS build\nFROM ${runtime.baseImage}\n`,
    "src/aspire/Teck.Cloud.AppHost/Identity/runtime.json": JSON.stringify(runtime),
    "src/packages/design-tokens/tokens.json": "{}",
    "src/packages/styles/preset.js": "export default {};",
    "src/packages/ui/button.tsx": "export default null;",
  })) {
    const path = join(root, file);
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(path, contents);
  }
  return root;
}

const imageId = `sha256:${"a".repeat(64)}`;
const installed = (fingerprint) => ({
  status: 0,
  stdout: JSON.stringify([
    { Id: imageId, Config: { Labels: { "org.teck.cloud.source-sha256": fingerprint } } },
  ]),
});
const missing = { status: 1, stderr: "Error response from daemon: No such image" };

test("owned fixture identity separates physical checkouts and source, not generated outputs", (t) => {
  const first = fixtureCheckout(t);
  const second = fixtureCheckout(t);
  const ready = (root) =>
    ensureFixtureImage({ root, run: () => installed(imageSourceFingerprint(root)) });
  const version = runtime.baseImage.split("@")[0].split(":").at(-1);
  const prefix = `localhost/teck/keycloak-fixture:${version}-`;
  const owner = (image, root) => {
    const fingerprint = imageSourceFingerprint(root);
    assert.equal(image.fingerprint, fingerprint);
    assert.ok(image.image.startsWith(prefix));
    assert.ok(image.image.endsWith(`-${fingerprint}`));
    const ownerPart = image.image.slice(prefix.length, -(fingerprint.length + 1));
    assert.match(ownerPart, /^[a-f0-9]{32}$/);
    return ownerPart;
  };
  const a = ready(first);
  const b = ready(second);
  const firstOwner = owner(a, first);
  assert.notEqual(firstOwner, owner(b, second));
  assert.equal(a.fingerprint, b.fingerprint);
  assert.equal(a.id, imageId);
  const generated = join(first, "src/apps/keycloak-theme/dist_keycloak");
  mkdirSync(generated);
  writeFileSync(join(generated, "theme.jar"), "not an input");
  assert.deepEqual(ready(first), a);
  writeFileSync(
    join(first, "src/packages/styles/preset.js"),
    "export default { darkMode: 'class' };",
  );
  const changed = ready(first);
  assert.equal(owner(changed, first), firstOwner);
  assert.notEqual(changed.fingerprint, a.fingerprint);
  assert.deepEqual(ready(second), b);
});

test("fixture preparation reuses verified images and builds missing or stale tags on the bound daemon", (t) => {
  const root = fixtureCheckout(t);
  const fingerprint = imageSourceFingerprint(root);
  for (const [initial, needsBuild] of [
    [installed(fingerprint), false],
    [missing, true],
    [installed("stale"), true],
  ]) {
    const commands = [];
    const responses = needsBuild ? [initial, { status: 0 }, installed(fingerprint)] : [initial];
    const endpoint = "unix:///run/test-fixture.sock";
    const result = ensureFixtureImage({
      root,
      endpoint,
      run(command, args) {
        assert.equal(command, "docker");
        assert.deepEqual(args.slice(0, 2), ["--host", endpoint]);
        commands.push(args.slice(2));
        return responses.shift();
      },
    });
    assert.deepEqual(commands[0], ["image", "inspect", result.image]);
    assert.equal(result.fingerprint, fingerprint);
    assert.equal(commands.length, needsBuild ? 3 : 1);
    if (needsBuild) {
      assert.deepEqual(
        commands[1],
        imageBuildCommand("docker", { ...runtime, image: result.image }, fingerprint).args,
      );
      assert.deepEqual(commands[2], commands[0]);
    }
    assert.equal(responses.length, 0);
  }
});

test("fixture preparation rejects daemon errors, failed builds and unverified post-build images", (t) => {
  const root = fixtureCheckout(t);
  for (const [responses, error] of [
    [[{ status: 1, stderr: "Cannot connect to the Docker daemon" }], /Could not inspect/],
    [[missing, { status: 2 }], /build failed/],
    [[missing, { status: 0 }, { status: 1, stderr: "inspect failed" }], /Could not inspect/],
    [[missing, { status: 0 }, installed("wrong-label")], /could not be verified/],
  ]) {
    assert.throws(() => ensureFixtureImage({ root, run: () => responses.shift() }), error);
    assert.equal(responses.length, 0);
  }
  assert.throws(
    () =>
      ensureFixtureImage({
        root,
        run: () => {
          const fingerprint = imageSourceFingerprint(root);
          writeFileSync(join(root, "src/packages/styles/preset.js"), "changed during inspect");
          return installed(fingerprint);
        },
      }),
    /inputs changed/,
  );
});

test("account languages follow realm-provided links and hide unavailable choices", () => {
  const supported = [
    { languageTag: "en", label: "English", url: "/realms/teck-local/account/?kc_locale=en" },
    { languageTag: "da", label: "Dansk", url: "/realms/teck-local/account/?kc_locale=da" },
  ];
  assert.deepEqual(accountLanguageLinks(undefined), []);
  assert.deepEqual(accountLanguageLinks({ supported: supported.slice(0, 1) }), []);
  assert.deepEqual(accountLanguageLinks({ supported }), supported);
  assert.deepEqual(accountLanguageLinks({ supported }, false), []);
});

test("local realm enables the account theme locales", () => {
  const realm = JSON.parse(
    readFileSync(
      new URL(
        "../../aspire/Teck.Cloud.AppHost/Identity/Realms/teck-local-realm.json",
        import.meta.url,
      ),
      "utf8",
    ),
  );
  assert.equal(realm.internationalizationEnabled, true);
  assert.equal(realm.defaultLocale, "en");
  assert.deepEqual(realm.supportedLocales, ["en", "da", "tr"]);
});

test("account profile exposes only declared fields, never Keycloak internal attributes", () => {
  const values = { nickname: ["Pat"], is_temporary_admin: ["true"] };
  assert.deepEqual(accountProfileFields({ attributes: values }), []);
  const fields = accountProfileFields({
    attributes: values,
    userProfileMetadata: {
      attributes: [
        { name: "nickname", displayName: "Nickname" },
        { name: "is_temporary_admin", displayName: "is_temporary_admin" },
        { name: "email", displayName: "Email" },
      ],
    },
  });
  assert.deepEqual(
    fields.map(({ name }) => name),
    ["nickname"],
  );
  assert.deepEqual(fields[0].value, ["Pat"]);
});

test("account appearance controls follow the selected language with a safe fallback", () => {
  assert.equal(accountControlLabels("en").themeLight, "Light");
  assert.equal(accountControlLabels("da").themeDark, "Mørk");
  assert.equal(accountControlLabels("tr").themeSystem, "Sistem");
  assert.equal(accountControlLabels("fr").themeLight, "Light");
});
