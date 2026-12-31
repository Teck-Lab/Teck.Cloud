import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

export function pointerValue(document, pointer) {
  if (pointer === "#") return document;
  let current = document;
  for (const raw of pointer.slice(2).split("/")) {
    const segment = raw.replaceAll("~1", "/").replaceAll("~0", "~");
    if (!current || typeof current !== "object" || !Object.hasOwn(current, segment))
      return undefined;
    current = current[segment];
  }
  return current;
}

function collectDocumentAnchors(value, anchors = new Set()) {
  if (Array.isArray(value)) {
    for (const child of value) collectDocumentAnchors(child, anchors);
    return anchors;
  }
  if (!value || typeof value !== "object") return anchors;
  for (const [key, child] of Object.entries(value)) {
    if ((key === "$anchor" || key === "$dynamicAnchor") && typeof child === "string")
      anchors.add(child);
    collectDocumentAnchors(child, anchors);
  }
  return anchors;
}

export function assertLocalReferenceBoundary(document, label) {
  const anchors = collectDocumentAnchors(document);
  const assertReference = (reference, pointer) => {
    assert.equal(
      typeof reference,
      "string",
      `${label} ${pointer} must be a string reference; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#/u,
      `${label} ${pointer} reference ${JSON.stringify(reference)} must resolve inside the validated document; external files and URLs are outside the validated boundary`,
    );
    if (reference === "#") return;
    if (reference.startsWith("#/")) {
      assert.notEqual(
        pointerValue(document, reference),
        undefined,
        `${label} ${pointer} reference ${reference} does not resolve inside the validated document`,
      );
      return;
    }
    const anchor = reference.slice(1);
    assert.ok(
      anchors.has(anchor),
      `${label} ${pointer} reference ${JSON.stringify(reference)} has no $anchor or $dynamicAnchor named ${anchor}`,
    );
  };
  const visit = (node, pointer) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const [index, child] of node.entries()) visit(child, `${pointer}/${index}`);
      return;
    }
    for (const [key, value] of Object.entries(node)) {
      const childPointer = `${pointer}/${key}`;
      if (key === "$id")
        assert.fail(
          `${label} ${childPointer} declares $id, which changes the base URI; external references are outside the validated boundary`,
        );
      if (key === "$ref" || key === "$dynamicRef") assertReference(value, childPointer);
      visit(value, childPointer);
    }
  };
  visit(document, "$");
}

function resolveFiles(args, cwd) {
  const files = args.flatMap((arg) => {
    if (!/[*?[\]{}]/u.test(arg)) return [path.resolve(cwd, arg)];
    return fs
      .globSync(arg, { cwd })
      .sort()
      .map((file) => path.resolve(cwd, file));
  });
  assert.ok(files.length > 0, "No Commerce HTTP OpenAPI files matched");
  return files;
}

function checkLocalReferenceFiles(args, cwd = process.cwd()) {
  const files = resolveFiles(args, cwd);
  for (const file of files) {
    const document = parse(fs.readFileSync(file, "utf8"));
    const label = path.relative(cwd, file) || file;
    assertLocalReferenceBoundary(document, label);
  }
  return files;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    checkLocalReferenceFiles(process.argv.slice(2));
  } catch (error) {
    console.error(error?.message ?? String(error));
    process.exitCode = 1;
  }
}
