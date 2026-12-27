import assert from "node:assert/strict";
import test from "node:test";
import { perFrame, viewerPage } from "./steel-viewer.mjs";

const ids = ["A", "B", "C"].map((x) => x.repeat(32));
const markup = `<body>
  if (tabs[activeTabId].websocket.readyState === WebSocket.OPEN) { tabs[activeTabId].intentionalClose = true; disconnect(); }
  if (index === tabList.length - 1) { activateTab(tab.id); }
  canvas._debouncedMouseMoveHandler = debounce(send,20);
  canvas.removeEventListener('mousemove', canvas._mouseMoveHandler);
  const dpr = window.devicePixelRatio || 1;
</body>`;

test("viewer scopes the three destinations and follows only on explicit request", () => {
  const html = viewerPage(markup, ids);
  assert.ok(html.includes(`tab.id === "${ids[0]}"`));
  for (const id of ids) assert.ok(html.includes(`[data-page-id="${id}"]`));
  assert.ok(html.includes("readyState <= WebSocket.OPEN"));
  assert.ok(html.includes("leaving.reconnecting = false"));
  assert.match(html, /Follow agent/);
  assert.match(html, /\?follow=1/);
  assert.doesNotMatch(html, /devtools|\/json\/|\/login|WebSocket\(/);
});
test("reject viewer drift and malformed or duplicate browser targets", () => {
  assert.throws(() => viewerPage("", ids), /Unsupported Steel viewer/);
  assert.throws(() => viewerPage(markup, [...ids.slice(0, 2), "</script>"]), /Invalid Steel tab/);
  assert.throws(() => viewerPage(markup, [ids[0], ids[0], ids[2]]), /Missing Steel tabs/);
});
test("pointer motion is coalesced without waiting for the gesture to end", (t) => {
  const frames = [],
    sent = [];
  const previous = globalThis.requestAnimationFrame;
  t.after(() => {
    if (previous) globalThis.requestAnimationFrame = previous;
    else delete globalThis.requestAnimationFrame;
  });
  globalThis.requestAnimationFrame = (fn) => frames.push(fn);
  const move = perFrame((event) => sent.push(event.x));
  for (let x = 0; x < 90; x++) {
    move({ x });
    if (x % 3 === 2) {
      assert.equal(frames.length, 1);
      frames.shift()();
      assert.equal(sent.at(-1), x);
    }
  }
  assert.equal(sent.length, 30);
});
