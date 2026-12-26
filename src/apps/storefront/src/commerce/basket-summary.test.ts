import { expect, test } from "bun:test";
import { summarizeBasket } from "./basket-summary";

const price = (amountMinor: number) => ({ amountMinor, currency: "USD" });
const plan = {
  offerId: "plan",
  tier: "shared",
  displayName: "Basic",
  basePrice: price(1200),
  addOns: [
    { code: "backup", displayName: "Backups", price: price(200) },
    { code: "support", displayName: "Support", price: price(400) },
  ],
};
const basket = {
  revision: 1,
  selection: { offerId: "plan", addOnCodes: ["support"] },
  total: price(1600),
};

test("lists the saved plan and only selected add-ons, using the basket total", () => {
  expect(summarizeBasket(basket, [plan])).toEqual({
    kind: "ready",
    offerId: "plan",
    name: "Basic",
    basePrice: price(1200),
    addons: [{ code: "support", displayName: "Support", price: price(400) }],
    total: price(1600),
    priceChanged: false,
  });
});
test("keeps unavailable selections and flags changed pricing without inventing a tax split", () => {
  expect(summarizeBasket(basket, [])).toMatchObject({
    kind: "ready",
    name: null,
    addons: [{ code: "support", price: null }],
    priceChanged: true,
    total: price(1600),
  });
  expect(summarizeBasket({ ...basket, total: price(1750) }, [plan])).toMatchObject({
    priceChanged: true,
    total: price(1750),
  });
  expect(summarizeBasket({ ...basket, selection: null, total: null }, [plan])).toEqual({
    kind: "empty",
  });
});
