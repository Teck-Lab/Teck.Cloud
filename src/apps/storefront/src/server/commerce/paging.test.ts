import { describe, expect, test } from "bun:test";
import * as fc from "fast-check";
import { readCursor } from "./paging";

describe("orders cursor", () => {
  test("preserves opaque cursors at the size limit and rejects ambiguous inputs", () => {
    fc.assert(
      fc.property(fc.string({ minLength: 1, maxLength: 512 }), fc.string(), (value, other) => {
        const cursor = value.padEnd(512, " ");
        expect(readCursor(cursor)).toEqual({ kind: "cursor", value: cursor });
        expect(readCursor(`${cursor}x`)).toEqual({ kind: "invalid" });
        expect(readCursor([value, other])).toEqual({ kind: "invalid" });
      }),
      { seed: 12502, numRuns: 100 },
    );
  });

  test("reads no cursor only when the query key is absent", () => {
    expect(readCursor(undefined)).toEqual({ kind: "none" });
  });

  test("accepts one opaque cursor value from the current URL", () => {
    expect(readCursor("cursor_orders_page_2")).toEqual({
      kind: "cursor",
      value: "cursor_orders_page_2",
    });
  });

  test("rejects empty, repeated and over-long cursor values", () => {
    expect(readCursor("")).toEqual({ kind: "invalid" });
    expect(readCursor(["a", "b"])).toEqual({ kind: "invalid" });
    expect(readCursor("x".repeat(513))).toEqual({ kind: "invalid" });
  });
});
