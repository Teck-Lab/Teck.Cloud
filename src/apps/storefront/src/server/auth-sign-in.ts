import { assertSameOrigin, safeReturnTo } from "./auth-claims";
import { BASE_AUTH_SCOPES } from "./auth-config";
import type { AppKind } from "./auth-env";

export class SignInInputError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "SignInInputError";
  }
}

export interface SignInApi {
  signInSocial(input: {
    headers: Headers;
    body: {
      provider: "keycloak";
      callbackURL: string;
      errorCallbackURL: string;
      scopes: string[];
    };
  }): Promise<{ url?: string }>;
}

/** Request the membership list without forcing a choice during authentication. */
export function buildSignInScopes(app: AppKind, organization: unknown): string[] {
  if (organization !== null)
    throw new SignInInputError("Tenant selection requires an authenticated session.");
  return app === "storefront" ? [...BASE_AUTH_SCOPES, "organization:*"] : [...BASE_AUTH_SCOPES];
}

export interface SignInRequest {
  readonly api: SignInApi;
  readonly app: AppKind;
  readonly baseURL: string;
  readonly headers: Headers;
  readonly returnTo: FormDataEntryValue | null;
  readonly organization: FormDataEntryValue | null;
}

/**
 * Starts the authorization-code flow on the server. The browser receives only
 * the provider URL; the callback sets both the PKCE state and session cookies.
 */
export async function performSignIn(request: SignInRequest): Promise<string> {
  assertSameOrigin(request.headers, request.baseURL);
  const scopes = buildSignInScopes(request.app, request.organization);
  const callbackURL = safeReturnTo(request.returnTo, request.baseURL);
  const result = await request.api.signInSocial({
    headers: request.headers,
    body: {
      provider: "keycloak",
      callbackURL,
      errorCallbackURL: "/sign-in?error=sign-in",
      scopes,
    },
  });
  if (!result.url) throw new SignInInputError("Sign-in could not be started.");
  return result.url;
}
