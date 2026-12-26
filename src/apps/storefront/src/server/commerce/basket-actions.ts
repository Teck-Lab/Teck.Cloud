"use server";

import { headers } from "next/headers";
import type { BasketActionResult, BasketSubmission } from "@/commerce/contracts";
import { getCommerceIdentity } from "@/server/auth";
import { performBasketSave } from "./basket";
import { readCommerceGatewayBaseUrl } from "./config";
import { createCommerceGateway } from "./gateway";
import { loadCommerce } from "./load";
import { toBasketView, toOffers } from "./map";

/** Bind saves and clears to the displayed scope using the submitting session. */
export async function putBasketAction(input: BasketSubmission): Promise<BasketActionResult> {
  return performBasketSave(
    {
      getIdentity: async () => getCommerceIdentity(await headers()),
      putBasket: (accessToken, basketInput) => {
        const gateway = createCommerceGateway({
          baseUrl: readCommerceGatewayBaseUrl(),
        });
        return gateway.putBasket(accessToken, basketInput);
      },
    },
    input,
  );
}

export async function readBasketSummary(organizationId: string) {
  const identity = await getCommerceIdentity(await headers(), organizationId);
  if (!identity) return { kind: "unauthorized" as const };
  const gateway = createCommerceGateway({ baseUrl: readCommerceGatewayBaseUrl() });
  const [basket, catalog] = await Promise.all([
    loadCommerce(() => gateway.getBasket(identity.accessToken)),
    loadCommerce(() => gateway.getCatalog(identity.accessToken)),
  ]);
  if (!basket.ok)
    return {
      kind: basket.kind === "unauthorized" ? ("unauthorized" as const) : ("error" as const),
    };
  return {
    kind: "loaded" as const,
    scope: identity.scope,
    basket: toBasketView(basket.value),
    offers: catalog.ok ? toOffers(catalog.value) : [],
  };
}
