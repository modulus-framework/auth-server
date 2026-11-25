// Admin API access: the SPA talks only to /bff/api/* on its own origin; the BFF
// proxies /bff/api/* to /admin/v1/*. The generated admin clients (from the module
// contracts) use /admin/v1/... paths, so we rewrite the prefix at fetch time.
// FR-CON-006: types are generated; no hand-written request/response types.
import { createAdminPlatformClient, createAdminOrganizationsClient, type BffClientOptions } from "@synvro/shared/api";

export function rewriteToBff(fetchImpl: typeof fetch): typeof fetch {
  return (input, init) => {
    const url = input instanceof Request ? input.url : new URL(String(input), window.location.origin).toString();
    if (url.includes("/admin/v1")) {
      const target = url.replace("/admin/v1", "/bff/api");
      if (input instanceof Request) {
        // jsdom's Request does not copy the method when used as init — rebuild explicitly.
        return fetchImpl(
          new Request(target, {
            method: input.method,
            headers: input.headers,
            body: input.body,
            credentials: input.credentials,
            mode: input.mode,
            cache: input.cache,
            redirect: input.redirect,
            referrerPolicy: input.referrerPolicy,
            integrity: input.integrity,
            ...(input.body !== null ? { duplex: "half" } : {}),
          } as RequestInit),
        );
      }
      return fetchImpl(target, init);
    }
    return fetchImpl(input, init);
  };
}

export type AdminClientOptions = Omit<BffClientOptions, "fetch">;

/** Same origin as the SPA; an absolute base also works under jsdom in tests. */
const BASE_URL = typeof window !== "undefined" ? window.location.origin : "http://localhost";

export function createProxiedAdminOrganizationsClient(options: AdminClientOptions) {
  return createAdminOrganizationsClient({ ...options, baseUrl: BASE_URL, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) });
}

export function createProxiedAdminPlatformClient(options: AdminClientOptions) {
  return createAdminPlatformClient({ ...options, baseUrl: BASE_URL, fetch: rewriteToBff(globalThis.fetch.bind(globalThis)) });
}
