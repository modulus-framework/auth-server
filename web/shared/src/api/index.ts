// Typed BFF API client (FR-CON-006 / FR-ACC-006): generated schemas + openapi-fetch.
// The SPA only ever talks to /bff/* on its own origin. No token ever reaches JavaScript:
// the BFF holds tokens server-side; we only send the session cookie (same-origin) and the
// CSRF token it handed us in GET /bff/user.

import createClient from "openapi-fetch";
import type { components as adminUnitsComponents, paths as adminUnitsPaths } from "./schema-admin-units.js";
import type { components as federationComponents, paths as federationPaths } from "./schema-federation.js";
import type { paths as consolePaths } from "./schema-console.js";
import type { paths as accountPaths } from "./schema-account.js";
import type { paths as adminOrganizationsPaths } from "./schema-admin-organizations.js";
import type { paths as adminPlatformPaths } from "./schema-admin-platform.js";
import type { paths as adminUsersPaths } from "./schema-admin-users.js";
import type { paths as sessionsPaths } from "./schema-sessions.js";
import type { paths as mfaPaths } from "./schema-mfa.js";
import type { paths as auditPaths } from "./schema-audit.js";
import type { paths as consentPaths } from "./schema-consent.js";
import type { paths as adminNotificationsPaths } from "./schema-admin-notifications.js";
import type { paths as adminKeysPaths } from "./schema-admin-keys.js";
import type { components as adminRolesComponents, paths as adminRolesPaths } from "./schema-admin-roles.js";
import type { paths as adminApplicationsPaths } from "./schema-admin-applications.js";
import type { components as adminApplicationsComponents } from "./schema-admin-applications.js";

export type ConsolePaths = consolePaths;
export type AccountPaths = accountPaths;
export type AdminOrganizationsPaths = adminOrganizationsPaths;
export type AdminPlatformPaths = adminPlatformPaths;
export type AdminUsersPaths = adminUsersPaths;
export type SessionsPaths = sessionsPaths;
export type MfaPaths = mfaPaths;
export type AuditPaths = auditPaths;
export type AdminNotificationsPaths = adminNotificationsPaths;
export type AdminKeysPaths = adminKeysPaths;
export type ConsentPaths = consentPaths;

export function createAdminOrganizationsClient(options: BffClientOptions) {
  return createBffClient<adminOrganizationsPaths>(options);
}
export function createAdminPlatformClient(options: BffClientOptions) {
  return createBffClient<adminPlatformPaths>(options);
}
export function createAdminUsersClient(options: BffClientOptions) {
  return createBffClient<adminUsersPaths>(options);
}
export function createSessionsClient(options: BffClientOptions) {
  return createBffClient<sessionsPaths>(options);
}
export function createConsentClient(options: BffClientOptions) {
  return createBffClient<consentPaths>(options);
}
export type Application = adminApplicationsComponents["schemas"]["Application"];
export type Resource = adminApplicationsComponents["schemas"]["Resource"];
export type Scope = adminApplicationsComponents["schemas"]["Scope"];
export type ScopeClaim = adminApplicationsComponents["schemas"]["ScopeClaim"];
export function createAdminApplicationsClient(options: BffClientOptions) {
  return createBffClient<adminApplicationsPaths>(options);
}
export type Role = adminRolesComponents["schemas"]["Role"];
export function createAdminRolesClient(options: BffClientOptions) {
  return createBffClient<adminRolesPaths>(options);
}
export type Unit = adminUnitsComponents["schemas"]["Unit"];
export type UnitMember = adminUnitsComponents["schemas"]["Member"];
export type Group = adminUnitsComponents["schemas"]["Group"];
export function createAdminUnitsClient(options: BffClientOptions) {
  return createBffClient<adminUnitsPaths>(options);
}
export function createAdminKeysClient(options: BffClientOptions) {
  return createBffClient<adminKeysPaths>(options);
}
export function createAdminNotificationsClient(options: BffClientOptions) {
  return createBffClient<adminNotificationsPaths>(options);
}
export function createAuditClient(options: BffClientOptions) {
  return createBffClient<auditPaths>(options);
}
export function createMfaClient(options: BffClientOptions) {
  return createBffClient<mfaPaths>(options);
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

/**
 * A copy of a request with another address, headers or credentials mode. The body is passed on as bytes: Firefox has no `Request.body`, so passing that on loses the
 * body, and Chromium sends a stream only over HTTP/2. Everything is named because jsdom does not copy the method from a Request used as init.
 */
export async function rebuildRequest(source: Request, url: string, headers: Headers = source.headers, credentials: RequestCredentials = source.credentials): Promise<Request> {
  const bytes = await source.clone().arrayBuffer();
  return new Request(url, {
    method: source.method,
    headers,
    body: bytes.byteLength > 0 ? bytes : null,
    credentials,
    mode: source.mode,
    cache: source.cache,
    redirect: source.redirect,
    referrerPolicy: source.referrerPolicy,
    integrity: source.integrity,
    signal: source.signal,
  });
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
      return (options.fetch ?? fetch)(await rebuildRequest(input, input.url, headers, "same-origin"));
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

export type IdentityProvider = federationComponents["schemas"]["IdentityProvider"];
export type LinkedAccount = federationComponents["schemas"]["LinkedAccount"];
/** Identity providers and linked accounts (spec 014), for the Console and the Account Portal. */
export function createFederationClient(options: BffClientOptions) {
  return createBffClient<federationPaths>(options);
}
