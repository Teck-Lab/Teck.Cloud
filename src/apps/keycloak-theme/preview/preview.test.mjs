import assert from "node:assert/strict";
import { test } from "node:test";
import { renderDeclaration } from "./prepare.mjs";
import { previewBase } from "./server.mjs";

test("Multica substitutes only the port, and worker and checkout links remain distinct", () => {
  const a = renderDeclaration("preview-local1.tecklab.dk");
  const b = renderDeclaration("preview-local1.tecklab.dk");
  assert.notEqual(a, b);
  const id = a.match(/server\.mjs ([a-f0-9]{32})/)[1];
  assert.ok(a.includes(`https://preview-local1.tecklab.dk/${id}/$MULTICA_PORT/`));
  assert.ok(a.includes(`http://127.0.0.1:$MULTICA_PORT/ready/${id}`));
  assert.ok(!a.includes("@ID@") && !a.includes("@HOST@"));
  assert.equal(previewBase(id, "41000"), `/${id}/41000/`);
  for (const host of [
    "127.0.0.1",
    "preview-local1.example.com/website",
    "preview-bad\nstart = 'cmd'",
  ]) {
    assert.throws(() => renderDeclaration(host));
  }
  for (const port of ["", "22", "48971", "8000/other", "65536"]) {
    assert.throws(() => previewBase(id, port));
  }
  assert.throws(() => previewBase("..", "41000"));
});
