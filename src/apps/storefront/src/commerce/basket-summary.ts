import type { BasketView, OfferView } from "./contracts";

export function summarizeBasket({ selection, total }: BasketView, offers: OfferView[]) {
  if (!selection) return { kind: "empty" as const };
  const offer = offers.find((item) => item.offerId === selection.offerId);
  const basePrice = offer?.basePrice ?? null;
  const addons = selection.addOnCodes.map(
    (code) =>
      offer?.addOns.find((item) => item.code === code) ?? { code, displayName: null, price: null },
  );
  const prices = [basePrice, ...addons.map((item) => item.price)];
  // The catalog can change between saving a selection and opening the drawer.
  const priceChanged =
    !total ||
    prices.some((price) => price?.currency !== total.currency) ||
    prices.reduce((sum, price) => sum + (price?.amountMinor ?? 0), 0) !== total.amountMinor;
  return {
    kind: "ready" as const,
    offerId: selection.offerId,
    name: offer?.displayName ?? null,
    basePrice,
    addons,
    total,
    priceChanged,
  };
}
