import { type DefaultTreeAdapterMap, parseFragment } from "parse5";

// Extract display text only. Never insert translated markup into a live document.
export function messageText(markup: string): string {
  if (!markup.includes("<") && !markup.includes("&")) return markup.trim();
  const text: string[] = [];
  function visit(node: DefaultTreeAdapterMap["childNode"]) {
    if ("value" in node) {
      text.push(node.value);
    } else if ("tagName" in node && node.tagName !== "script" && node.tagName !== "style") {
      node.childNodes.forEach(visit);
    }
  }
  parseFragment(markup).childNodes.forEach(visit);
  return text.join("").trim();
}
