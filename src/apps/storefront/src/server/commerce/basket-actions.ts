"use server";

import { headers } from "next/headers";
import type { BasketActionResult, BasketSubmission } from "@/commerce/contracts";
import { getCommerceIdentity } from "@/server/auth";
import { performBasketSave } from "./basket";
import { readCommerceGatewayBaseUrl } from "./config";
import { createCommerceGateway } from "./gateway";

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
