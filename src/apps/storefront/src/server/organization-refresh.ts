import type { AuthEnv } from "./auth-env";
import type { RefreshedTokens } from "./auth-grant";

// Only send a server-verified membership alias. Keycloak rechecks membership
// and the returned access token must contain exactly that organization.
export async function refreshForOrganization(
  env: AuthEnv,
  refreshToken: string,
  alias: string,
): Promise<RefreshedTokens | null> {
  const response = await fetch(env.issuer + "/protocol/openid-connect/token", {
    method: "POST",
    body: new URLSearchParams({
      client_id: env.clientId,
      client_secret: env.clientSecret,
      grant_type: "refresh_token",
      refresh_token: refreshToken,
      scope: "openid profile email organization:" + alias,
    }),
    cache: "no-store",
    redirect: "error",
    signal: AbortSignal.timeout(8000),
  });
  if (!response.ok) return null;
  const data = await response.json();
  return {
    accessToken: data.access_token,
    refreshToken: data.refresh_token,
    refreshTokenExpiresAt:
      typeof data.refresh_expires_in === "number" && data.refresh_expires_in > 0
        ? new Date(Date.now() + data.refresh_expires_in * 1000)
        : undefined,
  };
}
