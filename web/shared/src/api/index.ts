// Typed BFF API client (FR-CON-006 / FR-ACC-006): generated schemas + openapi-fetch.
// The SPA only ever talks to /bff/* on its own origin. No token ever reaches JavaScript:
// the BFF holds tokens server-side; we only send the session cookie (same-origin) and the
// CSRF token it handed us in GET /bff/user.

import createClient from "openapi-fetch";
import type { paths as consolePaths } from "./schema-console.js";
import type { paths as accountPaths } from "./schema-account.js";
import type { paths as adminOrganizationsPaths } from "./schema-admin-organizations.js";
import type { paths as adminPlatformPaths } from "./schema-admin-platform.js";
import type { paths as adminUsersPaths } from "./schema-admin-users.js";

export type ConsolePaths = consolePaths;
export type AccountPaths = accountPaths;
export type AdminOrganizationsPaths = adminOrganizationsPaths;
export type AdminPlatformPaths = adminPlatformPaths;
export type AdminUsersPaths = adminUsersPaths;

export function createAdminOrganizationsClient(options: BffClientOptions) {
  return createBffClient<adminOrganizationsPaths>(options);
}
export function createAdminPlatformClient(options: BffClientOptions) {
  return createBffClient<adminPlatformPaths>(options);
}
export function createAdminUsersClient(options: BffClientOptions) {
  return createBffClient<adminUsersPaths>(options);
}

/** Returns the in-memory CSRF token from GET /bff/user, or null when unauthenticated. */
export type CsrfProvider = () => string | null;

export interface BffClientOptions {
  fetch?: typeof fetch;
  /** Default "" (same origin, browser). Tests pass an absolute URL. */
  baseUrl?: string;
  getCsrfToken: CsrfProvider;
  /** Fresh UUID per create-POST; the caller reuses it on retry. */
  newIdempotencyKey?: () => string;
}

export interface BffRequestInit extends RequestInit {
  /** Sent as the Idempotency-Key header on create-POSTs; reuse the same value on retry. */
  idempotencyKey?: string;
}

function isStateChanging(method: string | undefined): boolean {
  const m = (method ?? "GET").toUpperCase();
  return m === "POST" || m === "PUT" || m === "PATCH" || m === "DELETE";
}

export function createBffClient<Paths extends {}>(options: BffClientOptions) {
  const newIdempotencyKey = options.newIdempotencyKey ?? (() => crypto.randomUUID());
  const wrappedFetch: typeof fetch = async (input, init) => {
    // openapi-fetch passes a Request as `input` with headers (and idempotencyKey)
    // attached; plain-init calls are also supported for non-generated fetches.
    const source = init ?? (input instanceof Request ? input : undefined);
    const requestInit = (source ?? {}) as BffRequestInit;
    const headers = new Headers(requestInit.headers);
    const method = (requestInit.method ?? (input instanceof Request ? input.method : "GET"));
    if (isStateChanging(method)) {
      const csrf = options.getCsrfToken();
      if (csrf !== null) {
        headers.set("X-CSRF-Token", csrf);
      }
      const idempotencyKey = requestInit.idempotencyKey ?? (isCreate(method, requestInit) ? newIdempotencyKey() : undefined);
      if (idempotencyKey !== undefined) {
        headers.set("Idempotency-Key", idempotencyKey);
      }
    }
    if (input instanceof Request) {
      // jsdom's Request does not copy the method when used as init — rebuild explicitly.
      return (options.fetch ?? fetch)(
        new Request(input.url, {
          method: input.method,
          headers,
          body: input.body,
          credentials: "same-origin",
          mode: input.mode,
          cache: input.cache,
          redirect: input.redirect,
          referrerPolicy: input.referrerPolicy,
          integrity: input.integrity,
          ...(input.body !== null ? { duplex: "half" } : {}),
        } as RequestInit),
      );
    }
    return (options.fetch ?? fetch)(input, { ...requestInit, headers, credentials: "same-origin" });
  };
  return createClient<Paths>({ baseUrl: options.baseUrl ?? "", fetch: wrappedFetch });
}

/** Only creating POSTs get an automatic Idempotency-Key (caller-provided wins). */
function isCreate(method: string, init: BffRequestInit): boolean {
  return method === "POST" && init.idempotencyKey === undefined;
}

// Typed clients for the two apps.
export function createConsoleClient(options: BffClientOptions) {
  return createBffClient<consolePaths>(options);
}
export function createAccountClient(options: BffClientOptions) {
  return createBffClient<accountPaths>(options);
}
