import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import test from "node:test";

test("the built theme ships the shared palette and web control styles", () => {
  const assets = new URL("./dist/assets/", import.meta.url);
  const css = readdirSync(assets)
    .filter((name) => name.endsWith(".css"))
    .map((name) => readFileSync(new URL(name, assets), "utf8"))
    .join("\n");
  const palette = JSON.parse(
    readFileSync(new URL("../../packages/design-tokens/tokens.json", import.meta.url), "utf8"),
  );
  for (const scheme of [palette.light, palette.dark]) {
    assert.ok(
      css.replaceAll(/\s/g, "").includes(`--primary:${scheme.primary.replaceAll(/\s/g, "")}`),
    );
  }
  assert.match(css, /--control-height:\s*[^;}]+/);
  assert.match(css, /\.h-control\s*\{/);
});
