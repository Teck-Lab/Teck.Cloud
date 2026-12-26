import { afterEach, beforeEach, expect, test } from "bun:test";
import { act, cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { createCheckoutGatewayStub, payableResult, SCOPE_A } from "@/checkout/testing/fixtures";
import { installMemoryIndexedDb, removeMemoryIndexedDb } from "@/checkout/testing/memory-indexeddb";
import type { BasketSubmission } from "@/commerce/contracts";
import { render } from "@/testing/render";
import { BasketPreview } from "./basket-preview";

beforeEach(() => installMemoryIndexedDb());
afterEach(() => {
  cleanup();
  removeMemoryIndexedDb();
});

const price = (amountMinor: number) => ({ amountMinor, currency: "USD" });
const offer = {
  offerId: "plan",
  displayName: "Database",
  tier: "dedicated",
  basePrice: price(3000),
  addOns: [
    { code: "backup", displayName: "Backups", price: price(200) },
    { code: "replicaReadAccess", displayName: "Replica", price: price(500) },
  ],
};
const selection = { offerId: "plan", addOnCodes: ["backup", "replicaReadAccess"] };
const button = (name: string) => screen.getByRole("button", { name });

function mountPreview() {
  const stub = createCheckoutGatewayStub();
  const saves: BasketSubmission[] = [];
  const redirects: string[] = [];
  render(
    <BasketPreview
      scope={SCOPE_A}
      snapshot={{ revision: 4, selection, total: price(3700) }}
      offers={[offer]}
      save={async (input) => {
        saves.push(input);
        return {
          status: 200,
          basket: {
            revision: input.expectedRevision + 1,
            selection: input.selection,
            total: input.selection ? price(3200) : null,
          },
        };
      }}
      submit={stub.submit}
      navigate={(url) => redirects.push(url)}
      close={() => {}}
    />,
  );
  return { stub, saves, redirects };
}

test("removing one add-on preserves the others and checks out the saved revision", async () => {
  const { stub, saves, redirects } = mountPreview();
  expect(screen.getByRole("link", { name: "Go to basket" }).getAttribute("href")).toBe("/basket");
  fireEvent.click(button("Remove Read replica access"));
  await screen.findByText("$32.00");
  expect(saves).toEqual([
    { scope: SCOPE_A, expectedRevision: 4, selection: { offerId: "plan", addOnCodes: ["backup"] } },
  ]);
  expect(screen.getByText("Backups")).toBeTruthy();
  await waitFor(() => expect(button("Checkout").hasAttribute("disabled")).toBe(false));
  fireEvent.click(button("Checkout"));
  await waitFor(() => expect(stub.calls).toHaveLength(1));
  expect(stub.calls[0]).toMatchObject({ scope: SCOPE_A, basketRevision: 5 });
  await act(async () => {
    stub.respond(0, payableResult());
  });
  await waitFor(() => expect(redirects).toHaveLength(1));
});

for (const label of ["Remove Database", "Clear basket"]) {
  test(`${label} clears the plan and all add-ons`, async () => {
    const { saves, stub } = mountPreview();
    fireEvent.click(button(label));
    await screen.findByText("Your basket is empty.");
    expect(saves).toEqual([{ scope: SCOPE_A, expectedRevision: 4, selection: null }]);
    expect(screen.queryByRole("button", { name: "Checkout" })).toBeNull();
    expect(stub.calls).toHaveLength(0);
  });
}
