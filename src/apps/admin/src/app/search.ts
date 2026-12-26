import Fuse from "fuse.js";
export function createSearch<T extends { title: string; description: string }>(items: T[]) {
  const index = new Fuse(items, {
    keys: [{ name: "title", weight: 2 }, "description"],
    threshold: 0.4,
    ignoreLocation: true,
  });
  return (value: string) =>
    value.trim() ? index.search(value.trim(), { limit: 6 }).map((result) => result.item) : items;
}
