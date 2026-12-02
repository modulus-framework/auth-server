// Account API access: the SPA talks only to /account/bff/api/* on its own origin; the BFF forwards that to
// /account/v1/* with the access token it keeps. The generated client (from the module's contract) uses the
// /account/v1/... paths, so the prefix is rewritten at fetch time. No hand-written request or response types.
import { createAdminUsersClient, createAuditClient, createConsentClient, createMfaClient, createSessionsClient, rebuildRequest } from "@synvro/shared/api";

const API = "/account/v1";
const BFF_API = "/account/bff/api";

export function rewriteToBff(fetchImpl: typeof fetch): typeof fetch {
  return async (input, init) => {
    const url = input instanceof Request ? input.url : new URL(String(input), window.location.origin).toString();
    if (url.includes(API)) {
      const target = url.replace(API, BFF_API);
      if (input instanceof Request) {
        return fetchImpl(await rebuildRequest(input, target));
      }
      return fetchImpl(target, init);
    }
    return fetchImpl(input, init);
  };
}

export function createAccountApi(getCsrfToken: () => string | null) {
  return createAdminUsersClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) });
}

/** The person's own sessions (FR-SES-003), from the sessions module's contract. */
export function createAccountSessionsApi(getCsrfToken: () => string | null) {
  return createSessionsClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) });
}

/** The person's own authenticator (FR-MFA-001), from the MFA module's contract. */
export function createAccountMfaApi(getCsrfToken: () => string | null) {
  return createMfaClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) });
}

/** The person's own sign-ins (FR-ACC-001), from the audit module's contract. */
export function createAccountAuditApi(getCsrfToken: () => string | null) {
  return createAuditClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) });
}

/** The person's own consents (FR-CNS-003), from the consent module's contract. */
export function createAccountConsentApi(getCsrfToken: () => string | null) {
  return createConsentClient({ getCsrfToken, baseUrl: window.location.origin, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) });
}
