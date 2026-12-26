import { expect, test } from "bun:test";
import { createSearch } from "./search";

test("handles typos, short queries and empty or missing matches locally", () => {
  const items = [
    { title: "Orders", description: "View payments" },
    { title: "Dashboard", description: "Overview" },
  ];
  const search = createSearch(items);
  expect(search("  ")).toEqual(items);
  expect(search("ordres")[0]).toEqual(items[0]);
  expect(search("PAYMENT")[0]).toEqual(items[0]);
  expect(search("zzzzzz")).toEqual([]);
});
