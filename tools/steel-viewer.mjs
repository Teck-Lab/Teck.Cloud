// The pinned Steel viewer already streams the selected tab in binary. Keep its
// input handling and tab discovery. Adapt only the session-local HTML response.
const targetPattern = /^[A-F0-9]{32}$/i;

export function targetId(id) {
  if (typeof id !== "string" || !targetPattern.test(id)) throw new Error("Invalid Steel tab.");
  return id;
}

// Runs in the viewer, with no access to the private CDP endpoint.
function followAgent() {
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = "Follow agent";
  button.setAttribute("aria-pressed", "false");
  button.title = "Switch to the tab used by the agent. Select any tab to stop following.";
  const bar = document.getElementById("tab-bar");
  bar.prepend(button);
  let request;
  function stop() {
    request?.abort();
    request = undefined;
    button.setAttribute("aria-pressed", "false");
  }
  async function poll(signal) {
    try {
      if (document.visibilityState !== "hidden") {
        const response = await fetch("?follow=1", { cache: "no-store", redirect: "error", signal });
        if (!response.ok) throw new Error();
        const id = await response.text();
        if (signal.aborted) return;
        if (!/^[A-F0-9]{32}$/i.test(id)) throw new Error();
        const tab = bar.querySelector(`[data-page-id="${id}"]`);
        if (tab && !tab.classList.contains("active")) tab.click();
      }
    } catch {
      if (!signal.aborted) stop();
      return;
    }
    if (!signal.aborted) setTimeout(() => poll(signal), 900);
  }
  button.addEventListener("click", () => {
    if (request) return stop();
    request = new AbortController();
    button.setAttribute("aria-pressed", "true");
    poll(request.signal);
  });
  bar.addEventListener(
    "click",
    (event) => {
      if (event.isTrusted && event.target.closest(".tab")) stop();
    },
    true,
  );
  window.addEventListener("pagehide", stop);
}

// Send the newest coordinates while the pointer is moving. A trailing timer
// alone can postpone hover and drag updates for an entire gesture.
export function perFrame(send) {
  let pending;
  return (event) => {
    if (!pending)
      requestAnimationFrame(() => {
        const latest = pending;
        pending = undefined;
        send(latest);
      });
    pending = event;
  };
}

export function viewerPage(page, targets) {
  const [store, admin, aspire] = targets.map(targetId);
  if (!aspire || new Set(targets).size !== 3 || targets.length !== 3)
    throw new Error("Missing Steel tabs.");
  function replace(match, value) {
    const next = page.replace(match, () => value);
    if (next === page) throw new Error("Unsupported Steel viewer version.");
    page = next;
  }
  // A fast second switch can leave the first cast connecting in the
  // background. Close both CONNECTING and OPEN sockets when leaving a tab.
  replace(
    /tabs\[activeTabId\]\.websocket\.readyState === WebSocket\.OPEN\) \{\s*tabs\[activeTabId\]\.intentionalClose = true;/,
    `tabs[activeTabId].websocket.readyState <= WebSocket.OPEN) {
       const leaving = tabs[activeTabId];
       leaving.reconnecting = false;
       leaving.websocket.onclose = null;
       leaving.websocket.onerror = null;`,
  );
  // Pin the initial selection once. Later tab discovery must not take
  // control away from a reviewer who is inspecting another page.
  replace(
    /if \(index === tabList\.length - 1\) \{\s*activateTab\(tab\.id\);\s*\}/,
    `if (tab.id === "${store}" && !tabs[activeTabId]) activateTab(tab.id);`,
  );
  replace(
    "canvas._debouncedMouseMoveHandler = debounce(",
    `canvas._debouncedMouseMoveHandler = (${perFrame.toString()})(`,
  );
  replace(
    "canvas.removeEventListener('mousemove', canvas._mouseMoveHandler);",
    "canvas.removeEventListener('mousemove', canvas._debouncedMouseMoveHandler);",
  );
  replace(
    "const dpr = window.devicePixelRatio || 1;",
    "const dpr = Math.min(window.devicePixelRatio || 1, Math.max(1, tabData.currentImageWidth / targetWidth));",
  );
  replace(
    "</body>",
    `<style>
    #tab-bar > button { flex: none; font: 500 12px system-ui; color: inherit; background: transparent; padding: 4px 10px; border: 1px solid #8888; border-radius: 6px; cursor: pointer; margin: 3px 6px; }
    #tab-bar > button[aria-pressed=true] { color: white; background: #2459b3; }
    [data-page-id="${store}"] .tab-title::before { content: "Storefront · "; }
    [data-page-id="${admin}"] .tab-title::before { content: "Admin · "; }
    [data-page-id="${aspire}"] .tab-title::before { content: "Aspire · "; }
  </style><script>(${followAgent.toString()})();</script></body>`,
  );
  return page;
}
