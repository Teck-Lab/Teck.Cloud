import assert from "node:assert/strict";
import test from "node:test";
import { preview } from "./aspire-preview.mjs";
import {
  activeTarget,
  attach,
  browserEnv,
  discover,
  openTabs,
  sessionId,
  steelArgs,
  steelPorts,
  viewer,
} from "./steel-preview.mjs";

const options = preview("41000", "tecklab.dk", 1);
const id = "13f55e71-4913-478a-b695-5730f472cf01";
const path = `/41000/v1/sessions/cast/${id}`;

test("each launch keeps API and CDP within its own Multica port block", () => {
  assert.deepEqual(steelPorts("41000"), { api: 41001, cdp: 41002 });
  assert.throws(() => steelPorts("65535"));
  const args = steelArgs(options, "browser-test", "example", "ca");
  assert.ok(args.includes("HOST=127.0.0.1"));
  assert.ok(args.includes("DOMAIN=preview.tecklab.dk/41000"));
  assert.ok(args.includes("store-1.tecklab.dk:127.0.0.2"));
  assert.ok(args.some((x) => x.includes("--remote-debugging-port=41002")));
  assert.doesNotMatch(args.join(" "), /ignore-certificate|0\.0\.0\.0|docker\.sock|--privileged/);
});

test("reject a viewer for another port or stale session", () => {
  const page = `const baseWsUrl = 'wss://preview.tecklab.dk${path}';`;
  assert.equal(sessionId(options, page), id);
  assert.throws(() => sessionId(options, page.replace("41000", "41010")));
  assert.throws(() => sessionId(options, page.replace("preview.", "other.")));
  assert.throws(() => viewer(options, "../bad"));
  assert.throws(() => viewer(options, id, "/tmp/teck-preview-test01/.."));
  const route = viewer(options, id, "/tmp/teck-preview-test01");
  assert.ok(route.includes(`redir * /41000/browser/${id} 302`));
  assert.ok(route.includes(`path ${path}`));
  assert.ok(route.includes("header Origin https://preview.tecklab.dk"));
  assert.ok(route.includes("127.0.0.1:41001"));
  assert.ok(route.includes("root * /tmp/teck-preview-test01/viewer"));
  assert.match(route, /query follow=1/);
  assert.match(route, /private, no-store/);
  assert.doesNotMatch(route, /steel-preview.json|\/v1\/sessions\/debug/);
  assert.doesNotMatch(route, /41002|json\/version/);
});

test("automation rejects a recycled port and scopes the client to the selected browser", () => {
  const record = { port: "41000", id, browser: `/devtools/browser/${id}` };
  const url = `ws://127.0.0.1:41002${record.browser}`;
  assert.throws(() => attach(record, `${url}-stale`));
  assert.throws(() => attach(record, url.replace("127.0.0.1", "other")));
  assert.deepEqual(attach(record, url), ["--session", `steel-${id}`, "--cdp", url]);
  const task = {
    MULTICA_TASK_ID: "task",
    AGENT_BROWSER_PIN_TAB: "1",
    AGENT_BROWSER_CDP: "9222",
    AGENT_BROWSER_CDP_HEADERS: "fixture",
    AGENT_BROWSER_CA_CERT: "fixture",
  };
  assert.deepEqual(browserEnv(url, id, task), {
    AGENT_BROWSER_SESSION: `steel-${id}`,
    AGENT_BROWSER_CDP: url,
  });
  assert.equal(task.AGENT_BROWSER_PIN_TAB, "1");
});

test("startup waits for the viewer after Chrome and respects cancellation", async (t) => {
  let probes = 0;
  const url = `ws://127.0.0.1:41002/devtools/browser/${id}`;
  t.mock.method(globalThis, "fetch", async (endpoint) => {
    if (endpoint === "http://127.0.0.1:41002/json/version")
      return Response.json({ webSocketDebuggerUrl: url });
    assert.equal(
      endpoint,
      "http://127.0.0.1:41001/v1/sessions/debug?interactive=true&showControls=true",
    );
    probes++;
    return probes === 1
      ? new Response("", { status: 503 })
      : new Response(`const baseWsUrl = 'wss://preview.tecklab.dk${path}';`);
  });
  const { record } = await discover(options, AbortSignal.timeout(3000));
  assert.equal(probes, 2);
  assert.equal(record.id, id);
  await assert.rejects(discover(options, AbortSignal.abort()), { name: "AbortError" });
});

test("launch all three apps on the same slot and return to the original tab", async () => {
  for (const slot of [1, 2]) {
    const commands = [];
    const targets = ["A", "B", "C"].map((x) => x.repeat(32));
    const result = await openTabs(preview("41000", "tecklab.dk", slot), async (...args) => {
      commands.push(args);
      if (args[0] === "tab" && args[1] === "new")
        return { targetId: targets[args[3] === "admin" ? 1 : 2] };
      if (args.length === 1) return { tabs: [{ active: true, tabId: "t7", targetId: targets[0] }] };
    });
    assert.deepEqual(result, targets);
    assert.deepEqual(commands, [
      ["open", `https://store-${slot}.tecklab.dk/`],
      ["tab"],
      ["tab", "new", "--label", "admin", `https://admin-${slot}.tecklab.dk/`],
      ["tab", "new", "--label", "aspire", `https://aspire-${slot}.tecklab.dk/__preview/login`],
      ["tab", "t7"],
    ]);
  }
});
test("reject malformed tab data and stop bootstrapping on command failure", async () => {
  assert.throws(() => activeTarget({ tabs: [] }));
  assert.throws(() => activeTarget({ tabs: [{ active: true, targetId: "../other" }] }));
  await assert.rejects(
    openTabs(options, async () => {
      throw new Error("offline");
    }),
    /offline/,
  );
});
