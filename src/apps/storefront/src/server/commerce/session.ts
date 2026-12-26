import "server-only";

import { headers } from "next/headers";
import { redirect } from "next/navigation";
import { type CommerceIdentity, getCommerceIdentity } from "@/server/auth";
import { CommerceUnavailableError } from "./problems";

export type StorefrontCommerceSession = {
  requestHeaders: Headers;
  identity: { accessToken: string; scope: string };
  paginationScope: string;
};

/**
 * Resolves the current Better Auth session into the opaque commerce identity.
 * Missing or ambiguous sessions redirect to the same-app sign-in; auth-store
 * failures fail closed before any gateway request.
 *
 * Both opaque scopes come from one grant snapshot, even during a tenant switch.
 */
export async function requireCommerceSession(
  returnTo = "/catalog",
): Promise<StorefrontCommerceSession> {
  const requestHeaders = await headers();

  let identity: CommerceIdentity | null;
  try {
    identity = await getCommerceIdentity(requestHeaders);
  } catch {
    throw new CommerceUnavailableError();
  }

  if (identity === null) {
    redirect(`/sign-in?returnTo=${encodeURIComponent(returnTo)}`);
  }

  return { requestHeaders, identity, paginationScope: identity.paginationScope };
}
