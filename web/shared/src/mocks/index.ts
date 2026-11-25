// Mock layer (MSW) for development and tests against the contracts (see web/README.md,
// "Working without the backend"). Fixtures live under web/shared/mocks.
import { http, HttpResponse, type HttpHandler } from "msw";
import { en } from "../i18n/index.js";

function problem(status: number, code: string, title: string, extra?: Record<string, unknown>) {
  return HttpResponse.json(
    {
      type: `https://docs.synvro.dev/errors/${code}`,
      title,
      status,
      code,
      traceId: "mock-trace",
      correlationId: "mock-correlation",
      ...extra,
    },
    { status, headers: { "content-type": "application/problem+json" } },
  );
}

export const bffUserFixture = {
  authenticated: true,
  displayName: "Mock Admin",
  organization: "01922a3f-0000-7000-8000-000000000001",
  csrfToken: "mock-csrf-token",
};

export const capabilitiesFixture = {
  platform: ["platform.stats.read", "organization.read"],
  organizations: [{ organizationId: bffUserFixture.organization, roles: ["organization-owner"], permissions: ["user.read"] }],
};

/** Handlers every mock scenario starts from; tests override with server.use(...). */
export const defaultHandlers: HttpHandler[] = [
  http.get("*/bff/user", () => HttpResponse.json(bffUserFixture)),
  http.get("*/bff/api/me/capabilities", () => HttpResponse.json(capabilitiesFixture)),
  http.get("*/bff/api/organizations/:id", () => HttpResponse.json({ id: bffUserFixture.organization, name: "Platform" })),
  http.get("*/bff/api/*", () => problem(503, "service.unavailable", en["error.service.unavailable"]!)),
  http.post("*/bff/api/*", () => problem(503, "service.unavailable", en["error.service.unavailable"]!)),
];

/** Error-scenario handlers covering every code in web/README.md ("Errors"). */
export const errorHandlers: Record<string, HttpHandler> = {
  unauthenticated: http.get("*/bff/api/*", () => problem(401, "auth.unauthenticated", en["error.auth.unauthenticated"]!)),
  stepUpRequired: http.post("*/bff/api/*", () => problem(403, "auth.step_up_required", en["error.auth.step_up_required"]!)),
  denied: http.post("*/bff/api/*", () => problem(403, "authz.denied", en["error.authz.denied"]!)),
  csrfInvalid: http.post("*/bff/api/*", () => problem(403, "csrf.invalid", en["error.csrf.invalid"]!)),
  concurrencyStale: http.put("*/bff/api/*", () => problem(412, "concurrency.stale", en["error.concurrency.stale"]!)),
  rateLimitExceeded: http.get("*/bff/api/*", () => problem(429, "rate_limit.exceeded", en["error.rate_limit.exceeded"]!, undefined)),
  validationFailed: http.post("*/bff/api/*", () =>
    problem(422, "validation.failed", en["error.validation.failed"]!, {
      errors: [{ field: "displayName", code: "required", message: "Display name is required." }],
    })),
  maintenance: http.get("*/bff/api/*", () => problem(503, "platform.maintenance", en["error.platform.maintenance"]!)),
};
