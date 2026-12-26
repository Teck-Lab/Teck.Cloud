import { expect, test } from "bun:test";
import { createBasketStore } from "./basket-store";

test("only newer confirmed revisions replace the basket within one tenant", () => {
  const a = createBasketStore(),
    b = createBasketStore();
  const cleared = { revision: 3, selection: null, total: null };
  a.getState().confirm(cleared);
  a.getState().confirm({
    revision: 2,
    selection: { offerId: "plan", addOnCodes: [] },
    total: { amountMinor: 100, currency: "DKK" },
  });
  expect(a.getState().basket).toEqual(cleared);
  expect(b.getState().basket).toBeNull();
});
