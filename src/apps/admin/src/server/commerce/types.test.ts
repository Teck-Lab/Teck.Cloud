import { describe, expect, test } from "bun:test";
import { makeAdminOrder, ORDER_ID, TENANT_ID } from "./fixtures.testing";
import { formatMoney, formatProductFamily, toOrderRows } from "./types";

function total(amountMinor: number, currency: string) {
  return { amountMinor, currency };
}

describe("formatMoney", () => {
  test("formats a two-decimal currency from minor units", () => {
    expect(formatMoney(total(3500, "USD"))).toBe("$35.00");
  });

  test("formats a zero-decimal currency without inflating the amount", () => {
    expect(formatMoney(total(3500, "JPY"))).toBe("¥3,500");
  });

  test("formats a three-decimal currency without dropping the third digit", () => {
    expect(formatMoney(total(1234, "KWD"))).toBe("KWD\u00a01.234");
    expect(formatMoney(total(5, "KWD"))).toBe("KWD\u00a00.005");
  });

  test("interprets the minor-unit ratio exactly at the contract bound", () => {
    const bound = 9_007_199_254_740_991;
    expect(formatMoney(total(bound, "JPY"))).toBe("¥9,007,199,254,740,991");
    expect(formatMoney(total(bound, "KWD"))).toBe("KWD\u00a09,007,199,254,740.991");
    expect(formatMoney(total(bound, "USD"))).toBe("$90,071,992,547,409.91");
  });

  test("keeps the existing fallback for an unreadable currency", () => {
    expect(formatMoney(total(1200, "US"))).toBe("12.00 US");
  });
});

describe("formatProductFamily", () => {
  test("shows the product name for a known family", () => {
    expect(formatProductFamily("postgresql", "Family not recorded")).toBe("PostgreSQL");
  });

  test("keeps an opaque future identifier as issued and ignores prototypes", () => {
    expect(formatProductFamily("future-db", "Family not recorded")).toBe("future-db");
    expect(formatProductFamily("constructor", "Family not recorded")).toBe("constructor");
  });

  test("uses the localized unavailable label for missing history", () => {
    expect(formatProductFamily(undefined, "Family not recorded")).toBe("Family not recorded");
    expect(formatProductFamily(undefined, "Familie ikke registreret")).toBe(
      "Familie ikke registreret",
    );
  });
});

describe("toOrderRows", () => {
  test("projects family on each row without exposing the stored offer reference", () => {
    const rows = toOrderRows(
      [
        makeAdminOrder(),
        makeAdminOrder({
          orderId: "9c0d1e2f-3a4b-4c5d-8e9f-001122334455",
          productFamilyId: undefined,
          offerId: undefined,
        }),
        makeAdminOrder({
          orderId: "8b1c2d3e-4f5a-4b6c-9d7e-102132435465",
          productFamilyId: "future-db",
        }),
      ],
      TENANT_ID,
      "en",
      "Family not recorded",
    );

    expect(rows).toHaveLength(3);
    expect(rows[0]).toEqual({
      id: ORDER_ID,
      href: `/orders/${TENANT_ID}/${ORDER_ID}`,
      tier: "dedicated",
      status: "pendingReadiness",
      total: "$35.00",
      family: "PostgreSQL",
    });
    expect(rows[1]?.family).toBe("Family not recorded");
    expect(rows[2]?.family).toBe("future-db");
    expect(JSON.stringify(rows)).not.toContain("postgres-dedicated-monthly");
  });
});
